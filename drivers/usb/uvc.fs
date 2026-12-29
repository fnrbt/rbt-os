module Uvc

// The bus registration is a composition input. Each ATTACH creates a camera
// worker; clients receive only the two directional ports for one VS interface.
// The capture port consumes a 32-byte buffer (fourcc, width, height, interval
// in 100-ns units, frame count: five i32s). Its return port produces zero or
// more frames followed by one terminal message, in order. There is at most
// one capture per stream at a time. Every word transfers exclusive ownership
// of its buffer (frame data starts after the 32-byte header). A zero image
// length means terminal. Unused capacity is cleared before granting a newly
// allocated buffer; receiver death sweeps even its queued, unaccepted grants.
// No USB slot, endpoint, reply-ring number or DMA address is a client input.
let private yuyv = 0x56595559
let private grey = 0x59455247
let private mjpg = 0x47504A4D
let private wireBytes = 32
let private maxFrame = 16 * 1024 * 1024 * 1<bytes>
let private depth = 5
let private packets = 32
let private isoStride = 4096<bytes>
let private maxStreams = 8

let private alloc (n: int<bytes>) = bufH (bufAlloc (int n))
let private release (h: BufH) = if h <> 0<bufh> then bufRelease (bufRaw h)
let private header = wireBytes * 1<bytes>

let private sendBuffer tx (h: BufH) =
    let serial = endpointReceiverForSend tx
    let raw = bufRaw h
    if serial <= 0 || bufShareTo raw serial <> 1 then false
    elif endpointTrySendTo tx serial raw = 1 then
        release h
        true
    else
        bufCancelGrant raw serial
        false

[<Measure>] type private interval100ns
let private intervalUnit value = value * 1<interval100ns>

type private Mode =
    { Format: int; Frame: int; Fourcc: int; Width: int; Height: int
      Length: int<bytes>; DefaultInterval: int<interval100ns>; Intervals: int<interval100ns>[]; Continuous: bool }

type private Stream =
    { Iface: int; Version: int; PrivacyIndex: int; mutable Address: int; mutable Bulk: bool
      mutable Modes: Mode list; mutable Alts: (int * int<bytes>) list }

let private readMode (a: KPtr) (n: int<bytes>) fmt fourcc =
    let w = kRd16 a 5<bytes>
    let h = kRd16 a 7<bytes>
    let frame = kRd8 a 3<bytes>
    let interval = intervalUnit (kRd32 a 21<bytes>)
    let count = kRd8 a 25<bytes>
    let entries = if count = 0 then 3 else count
    let length =
        if fourcc = mjpg then int64 (kRd32 a 17<bytes>)
        else int64 w * int64 h * (if fourcc = yuyv then 2L else 1L)
    if frame = 0 || w = 0 || h = 0 || length <= 0L || length > int64 maxFrame || interval <= 0<interval100ns> ||
       n < 26<bytes> + entries * 4<bytes> || (fourcc = yuyv && w % 2 <> 0) then None
    else
        let values = Array.init entries (fun i -> intervalUnit (kRd32 a (26<bytes> + i * 4<bytes>)))
        if Array.exists (fun value -> value <= 0<interval100ns>) values || (count = 0 && values.[0] > values.[1]) then None
        else Some { Format = fmt; Frame = frame; Fourcc = fourcc; Width = w; Height = h
                    Length = int length * 1<bytes>; DefaultInterval = interval; Intervals = values; Continuous = count = 0 }

let private streamOf ifn (streams: Stream list) = List.tryFind (fun s -> s.Iface = ifn) streams

let private parse (cfg: BufH) (len: int<bytes>) speed =
    let b = bufAtK cfg 0 (int len)
    // VC_HEADER.baInterfaceNr binds each VS to its controlling function.
    // Do not assume VC = VS - 1, or that an RGB/IR pair shares a terminal.
    let controls = Array.zeroCreate<int> 256
    let versions = Array.zeroCreate<int> 256
    let privacy = Array.zeroCreate<int> 256
    let mutable streams = []
    let mutable pos = 0<bytes>
    let mutable cls = 0
    let mutable sub = 0
    let mutable alt = 0
    let mutable ifn = 0
    let mutable format = 0
    let mutable fourcc = 0
    let mutable count = 0
    let mutable current = None
    let mutable companion = false
    while not (kIsNull b) && pos + 2<bytes> <= len do
        let a = kAdd b pos
        let n = kRd8 a 0<bytes> * 1<bytes>
        let kind = kRd8 a 1<bytes>
        if n < 2<bytes> || n > len - pos then pos <- len
        else
            if kind = 5 then companion <- false
            match kind with
            | 4 when n >= 9<bytes> ->
                ifn <- kRd8 a 2<bytes>
                alt <- kRd8 a 3<bytes>
                cls <- kRd8 a 5<bytes>
                sub <- kRd8 a 6<bytes>
                format <- 0
                fourcc <- 0
                if cls = 14 && sub = 2 then
                    let vc = controls.[ifn] - 1
                    if alt = 0 && vc >= 0 && versions.[vc] <> 0 && count < maxStreams && Option.isNone (streamOf ifn streams) then
                        let index = if privacy.[vc] > 0 then (privacy.[vc] <<< 8) ||| vc else 0
                        streams <- { Iface = ifn; Version = versions.[vc]; PrivacyIndex = index
                                     Address = 0; Bulk = false; Modes = []; Alts = [] } :: streams
                        count <- count + 1
                    current <- streamOf ifn streams
                else current <- None
            | 0x24 when n >= 12<bytes> && cls = 14 && sub = 1 && alt = 0 && kRd8 a 2<bytes> = 1 ->
                let count = kRd8 a 11<bytes>
                if n >= (12 + count) * 1<bytes> then
                    versions.[ifn] <- kRd16 a 3<bytes>
                    for i = 0 to count - 1 do
                        controls.[kRd8 a ((12 + i) * 1<bytes>)] <- ifn + 1
            | 0x24 when n >= 15<bytes> && cls = 14 && sub = 1 && alt = 0 &&
                        kRd8 a 2<bytes> = 2 && kRd16 a 4<bytes> = 0x0201 ->
                // CT_PRIVACY_CONTROL is bit 18, selector 0x11. Multiple
                // camera terminals need signal-path routing; never guess.
                let size = kRd8 a 14<bytes>
                let terminal = kRd8 a 3<bytes>
                privacy.[ifn] <-
                    if privacy.[ifn] = 0 && terminal > 0 && size >= 3 && (15 + size) * 1<bytes> <= n &&
                       kRd8 a 17<bytes> &&& 4 <> 0 then terminal
                    else -1
            | _ ->
                match current with
                | None -> ()
                | Some s ->
                    if kind = 0x24 && n >= 3<bytes> && alt = 0 then
                        match kRd8 a 2<bytes> with
                        | 1 when n >= 7<bytes> ->
                            let ep = kRd8 a 6<bytes>
                            if ep &&& 0x80 <> 0 && ep &&& 15 <> 0 then s.Address <- ep
                        | 4 when n >= 27<bytes> ->
                            format <- kRd8 a 3<bytes>
                            let id = kRd32 a 5<bytes>
                            let id2 = kRd32 a 9<bytes>
                            let bpp = kRd8 a 21<bytes>
                            fourcc <-
                                if kRd64 a 13<bytes> <> 0x719B3800AA000080L then 0
                                elif id = 0x32595559 && id2 = 0x00100000 && bpp = 16 then yuyv
                                elif bpp = 8 && ((id2 = 0x00100000 && (id = 0x30303859 || id = 0x20203859)) ||
                                                  (id = 0x32 && id2 = 0x00100002)) then grey
                                else 0
                        | 6 when n >= 11<bytes> -> format <- kRd8 a 3<bytes>; fourcc <- mjpg
                        | 4 | 6 | 0x0C | 0x10 | 0x12 -> format <- 0; fourcc <- 0
                        | st when n >= 26<bytes> && format <> 0 &&
                                  ((st = 5 && (fourcc = yuyv || fourcc = grey)) || (st = 7 && fourcc = mjpg)) ->
                            match readMode a n format fourcc with
                            | Some m -> s.Modes <- m :: s.Modes
                            | None -> ()
                        | _ -> ()
                    elif kind = 5 && n >= 7<bytes> && s.Address <> 0 && kRd8 a 2<bytes> = s.Address then
                        let attr = kRd8 a 3<bytes> &&& 3
                        if alt = 0 && attr = 2 then s.Bulk <- true
                        elif alt > 0 && attr = 1 then
                            if speed >= XSPEED_SUPER then companion <- true
                            else
                                let raw = kRd16 a 4<bytes>
                                let mult = if speed = XSPEED_HIGH then (raw >>> 11) &&& 3 else 0
                                if mult < 3 then s.Alts <- (alt, (raw &&& 2047) * (1 + mult) * 1<bytes>) :: s.Alts
                    elif kind = 0x30 && n >= 6<bytes> && companion then
                        s.Alts <- (alt, kRd16 a 4<bytes> * 1<bytes>) :: s.Alts
            if kind <> 5 then companion <- false
            pos <- pos + n
    streams
    |> List.filter (fun s -> s.Address <> 0 && (s.Bulk || not (List.isEmpty s.Alts)) && not (List.isEmpty s.Modes))
    |> List.rev |> List.toArray

let private intervalOf (m: Mode) want =
    if want <= 0<interval100ns> then m.DefaultInterval
    elif m.Continuous then
        let low = m.Intervals.[0]
        let high = m.Intervals.[1]
        let step = m.Intervals.[2]
        let relative = int64 (max low (min high want) - low)
        low + int (min (int64 ((high - low) / step)) ((relative + int64 step / 2L) / int64 step)) * step
    else
        let mutable closest = m.Intervals.[0]
        for i = 1 to m.Intervals.Length - 1 do
            let x = m.Intervals.[i]
            if abs (int64 x - int64 want) < abs (int64 closest - int64 want) then closest <- x
        closest

let private selectMode (s: Stream) fourcc w h want =
    // A function can advertise the same dimensions in multiple frame
    // descriptors, with different supported intervals (e.g. the IR sensor).
    let mutable score = 9223372036854775807L
    let mutable result = None
    for m in s.Modes do
        if m.Fourcc = fourcc && m.Width = w && m.Height = h then
            let interval = intervalOf m want
            let distance = if want = 0<interval100ns> then 0L else abs (int64 interval - int64 want)
            if distance <= score then
                score <- distance
                result <- Some (struct (m, interval))
    result

type private Bus =
    { Slot: int; Port: int; Request: RingH; Reply: RingH; Io: BufH
      mutable Outstanding: int; mutable Gone: bool; mutable Failed: bool }

let private writeUsb (b: Bus) msg op dci arg (n: int<bytes>) (data: BufH) (off: int<bytes>) (results: BufH) =
    let p = msgPayloadK msg
    kWr64 p 0<bytes> (int64 op)
    kWr64 p 8<bytes> (int64 ((b.Slot <<< 8) ||| dci))
    kWr64 p 16<bytes> arg
    kWr64 p 24<bytes> (int64 n)
    kWr64 p 32<bytes> (int64 data)
    kWr64 p 40<bytes> (int64 b.Reply)
    kWr64 p 48<bytes> 0L
    kWr64 p 56<bytes> (int64 off)
    kWr64 p 64<bytes> (int64 results)

let private postUsb (b: Bus) msg (data: BufH) (results: BufH) =
    let serial = ringReaderSerial (int b.Request)
    let share h = h = 0<bufh> || bufShareTo (bufRaw h) serial = 1
    let undo h = if h <> 0<bufh> then bufCancelGrant (bufRaw h) serial
    if serial <= 0 then
        b.Gone <- true
        false
    elif not (share data) then false
    elif not (share results) then
        undo data
        false
    else
        let sent = usbClassSend (int b.Request) msg
        if sent = 1 then
            b.Outstanding <- b.Outstanding + 1
            true
        else
            if sent = RING_CLOSED then b.Gone <- true
            undo results
            undo data
            false

let private complete (b: Bus) msg =
    b.Outstanding <- b.Outstanding - 1
    let st = int (kRd64 (msgPayloadK msg) 48<bytes>)
    if st = -19 then b.Gone <- true
    st

let private call (b: Bus) op dci arg n data =
    if b.Gone then -19
    elif b.Failed then -110
    else
        let m = usbClassAlloc ()
        if m = 0 then -12
        else
            writeUsb b m op dci arg n data 0<bytes> 0<bufh>
            if not (postUsb b m data 0<bufh>) then
                msgRelease m
                if b.Gone then -19 else -11
            else
                let evt = Recv (int b.Reply)
                let deadline = deadlineInMs 3000L<ms>
                let mutable r = usbClassDecode (syncUntil evt deadline)
                while r > 0 && r <> m do
                    complete b r |> ignore
                    msgRelease r
                    r <- usbClassDecode (syncUntil evt deadline)
                if r = RING_CLOSED then
                    b.Gone <- true
                    b.Failed <- true
                    -19
                elif r <= 0 then
                    // The bus still owns the request and its own buffer ref.
                    // Never issue a second transaction using this control buffer.
                    b.Failed <- true
                    -110
                else
                    let st = complete b m
                    let actual = int (kRd64 (msgPayloadK m) 24<bytes>)
                    msgRelease m
                    if st = 0 && op = 10 && actual <> int n then -71 else st

let private control b get request value index size =
    let bm = if get then 0xA1L elif size = 0<bytes> then 0x02L else 0x21L
    let setup = bm ||| (int64 request <<< 8) ||| (int64 value <<< 16) ||| (int64 index <<< 32)
    call b 10 0 setup size (if size > 0<bytes> then b.Io else 0<bufh>)

// Only GET_CUR, never change the user's shutter. An advertised control
// must return an explicit open state before we negotiate a capture.
let private privacyStatus b (s: Stream) =
    if s.PrivacyIndex = 0 then 0
    else
        let st = control b true 0x81 0x1100 s.PrivacyIndex 1<bytes>
        if st <> 0 then st
        else
            match kRd8 (bufAddrK b.Io) 0<bytes> with
            | 0 -> 0
            | 1 -> -13
            | _ -> -71

let private setAlt b (s: Stream) alt = call b 11 0 (int64 (s.Iface ||| (alt <<< 8))) 0<bytes> 0<bufh>

let private pickAlt (s: Stream) need =
    let mutable best = -1
    let mutable size = isoStride + 1<bytes>
    for (alt, capacity) in s.Alts do
        if capacity >= need && (capacity < size || (capacity = size && alt < best)) then
            best <- alt
            size <- capacity
    best

let private negotiate b (s: Stream) (m: Mode) wanted =
    let n = if s.Version >= 0x0150 then 48<bytes> elif s.Version >= 0x0110 then 34<bytes> else 26<bytes>
    let p = bufAddrK b.Io
    kZero p n
    // Seed clock/quality fields from the device when supported. GET_DEF is
    // optional on older hardware; a stall does not preclude PROBE/COMMIT.
    let initial = control b true 0x87 0x0100 s.Iface n
    let failure st = struct (st, 0, 0<bytes>, 0<bytes>, 0)
    if b.Failed || b.Gone then failure initial
    else
        if initial <> 0 then kZero p n
        kWr16 p 0<bytes> 1
        kWr8 p 2<bytes> m.Format
        kWr8 p 3<bytes> m.Frame
        kWr32 p 4<bytes> (int wanted)
        let st = control b false 1 0x0100 s.Iface n
        let st = if st = 0 then control b true 0x81 0x0100 s.Iface n else st
        if st <> 0 then failure st
        else
            let interval = intervalUnit (kRd32 p 4<bytes>)
            let frame = if m.Fourcc = mjpg then kRd32 p 18<bytes> * 1<bytes> else m.Length
            let payload = kRd32 p 22<bytes> * 1<bytes>
            let alt = if s.Bulk then 0 else pickAlt s payload
            let valid = kRd8 p 2<bytes> = m.Format && kRd8 p 3<bytes> = m.Frame && interval > 0<interval100ns> && intervalOf m interval = interval &&
                        frame > 0<bytes> && frame <= maxFrame && payload > 2<bytes> &&
                        (if s.Bulk then payload <= 65536<bytes> else alt >= 0)
            if not valid then failure -71
            else
                let st = control b false 1 0x0200 s.Iface n
                let st = if st = 0 && not s.Bulk then setAlt b s alt else st
                struct (st, alt, frame, payload, int interval)

type private Capture =
    { Output: SendEndpoint; Mode: Mode; Interval: int; Limit: int; Capacity: int<bytes>
      mutable Buffer: BufH; mutable Fill: int<bytes>; mutable Fid: int
      mutable Broken: bool; mutable Ended: bool; mutable Count: int }

let private eventFields p st fourcc w height interval seq n =
    kWr32 p 0<bytes> 0
    kWr32 p 4<bytes> st
    kWr32 p 8<bytes> fourcc
    kWr32 p 12<bytes> w
    kWr32 p 16<bytes> height
    kWr32 p 20<bytes> interval
    kWr32 p 24<bytes> seq
    kWr32 p 28<bytes> n

let private publish (c: Capture) =
    // A slow reader may lose a frame, but cannot fill the terminal's slot.
    if endpointSendRoom c.Output > 1 then
        let mode = c.Mode
        let used = wireBytes + int c.Fill
        let raw = bufRaw c.Buffer
        eventFields (bufAtK c.Buffer 0 wireBytes) 0 mode.Fourcc mode.Width mode.Height c.Interval c.Count (int c.Fill)
        bufFill raw used (bufCap raw - used) 0
        bufSetLen raw used
        if sendBuffer c.Output c.Buffer then
            c.Buffer <- 0<bufh>
            c.Count <- c.Count + 1

let private jpegEnds h n =
    if n < 4<bytes> then false
    else
        let head = bufAtK h wireBytes 2
        let tail = bufAtK h (wireBytes + int n - 2) 2
        not (kIsNull head) && not (kIsNull tail) && kRd16 head 0<bytes> = 0xD8FF && kRd16 tail 0<bytes> = 0xD9FF

let private finishFrame (c: Capture) =
    if not c.Broken && c.Count < c.Limit && c.Buffer <> 0<bufh> &&
       (if c.Mode.Fourcc = mjpg then jpegEnds c.Buffer c.Fill else c.Fill = c.Capacity) then publish c
    c.Ended <- true

let private consumePayload (c: Capture) h (off: int<bytes>) (n: int<bytes>) =
    if n > 0<bytes> && c.Count < c.Limit then
        let p = bufAtK h (int off) (int n)
        if n < 2<bytes> || kIsNull p then c.Broken <- true
        else
            let len = kRd8 p 0<bytes> * 1<bytes>
            let flags = kRd8 p 1<bytes>
            let minHeader = 2<bytes> + (if flags &&& 4 <> 0 then 4<bytes> else 0<bytes>) + (if flags &&& 8 <> 0 then 6<bytes> else 0<bytes>)
            if len < minHeader || len > n then c.Broken <- true
            else
                let fid = flags &&& 1
                if fid <> c.Fid then
                    if not c.Ended && c.Fid >= 0 then finishFrame c
                    c.Fid <- fid
                    c.Fill <- 0<bytes>
                    c.Broken <- false
                    c.Ended <- false
                if not c.Ended && c.Count < c.Limit then
                    if flags &&& 0x40 <> 0 then c.Broken <- true
                    let body = n - len
                    if body > c.Capacity - c.Fill then c.Broken <- true
                    if body > 0<bytes> && not c.Broken then
                        if c.Buffer = 0<bufh> then c.Buffer <- alloc (header + c.Capacity)
                        if c.Buffer = 0<bufh> || bufCopy (bufRaw c.Buffer) (int (header + c.Fill)) (bufRaw h) (int (off + len)) (int body) <> int body then c.Broken <- true
                        else c.Fill <- c.Fill + body
                    if flags &&& 2 <> 0 then finishFrame c

type private Transfer =
    { Message: int; Data: BufH; Offset: int<bytes>; Results: BufH; mutable Busy: bool }

let private transfer bulk pay =
    let data = alloc (if bulk then 2 * pay else packets * isoStride)
    let offset =
        if bulk && data <> 0<bufh> then
            let dma = bufDmaK data 0 (int pay)
            let room = (65536 - int (dmaRaw dma &&& 65535L)) * 1<bytes>
            if room < pay then room else 0<bytes>
        else 0<bytes>
    { Message = usbClassAlloc (); Data = data; Offset = offset
      Results = (if bulk then 0<bufh> else alloc (packets * 8<bytes>)); Busy = false }

let private submit b (t: Transfer) dci bulk pay =
    if t.Message <> 0 && t.Data <> 0<bufh> && (bulk || t.Results <> 0<bufh>) then
        if bulk then writeUsb b t.Message 12 dci (int64 pay) 0<bytes> t.Data t.Offset 0<bufh>
        else writeUsb b t.Message 14 dci (int64 packets) isoStride t.Data 0<bytes> t.Results
        t.Busy <- postUsb b t.Message t.Data t.Results
        t.Busy
    else false

let private dataDone (c: Capture) (t: Transfer) bulk =
    if bulk then
        let n = int (kRd64 (msgPayloadK t.Message) 24<bytes>) * 1<bytes>
        consumePayload c t.Data t.Offset n
    else
        let p = bufAddrK t.Results
        for i = 0 to packets - 1 do
            let r = kRd64 p (i * 8<bytes>)
            let cc = int ((r >>> 32) &&& 255L)
            if cc = 1 || cc = 13 then
                consumePayload c t.Data (i * isoStride) (int r * 1<bytes>)
            else c.Broken <- true

let private pump (b: Bus) (s: Stream) (c: Capture) pay =
    let dci = (s.Address &&& 15) * 2 + 1
    let ts = Array.init depth (fun _ -> transfer s.Bulk pay)
    let mutable active = 0
    let mutable status = 0
    let mutable errors = 0
    for t in ts do
        if submit b t dci s.Bulk pay then active <- active + 1
    if active = 0 then status <- if b.Gone then -19 else -12
    let evt = Recv (int b.Reply)
    let mutable progress = deadlineInMs 3000L<ms>
    while active > 0 && status = 0 && c.Count < c.Limit do
        let r = usbClassDecode (syncUntil evt progress)
        if r = RING_CLOSED then
            b.Gone <- true
            b.Failed <- true
            status <- -19
        elif r <= 0 then status <- -110
        else
            let st = complete b r
            match Array.tryFind (fun t -> t.Message = r) ts with
            | None -> msgRelease r
            | Some t ->
                active <- active - 1
                t.Busy <- false
                if st = 0 then
                    let before = c.Count
                    dataDone c t s.Bulk
                    if before <> c.Count then progress <- deadlineInMs 3000L<ms>
                else
                    c.Broken <- true
                    errors <- errors + 1
                if b.Gone then status <- -19
                elif endpointReceiverForSend c.Output <= 0 then status <- -125
                elif errors >= 16 then status <- st
                elif c.Count < c.Limit && submit b t dci s.Bulk pay then active <- active + 1
    if c.Count < c.Limit && status = 0 then status <- -11
    // Stop before dropping buffers. The completion wait may also consume
    // cancelled transfer messages; the bus releases each of its refs first.
    let stop = call b 15 dci 0L 0<bytes> 0<bufh>
    let idle = if s.Bulk then control b false 1 0 s.Address 0<bytes> else setAlt b s 0
    while b.Outstanding > 0 && not b.Failed do
        let r = usbClassDecode (syncUntil evt (deadlineInMs 3000L<ms>))
        if r <= 0 then
            if r = RING_CLOSED then b.Gone <- true
            b.Failed <- true
        else
            complete b r |> ignore
            msgRelease r
    for t in ts do
        if not t.Busy && t.Message <> 0 then msgRelease t.Message
        release t.Results
        release t.Data
    release c.Buffer
    if b.Gone then -19 elif status <> 0 then status elif stop <> 0 then stop else idle

let private printMode port iface fourcc w h interval =
    putS " port="; putd port; putS " if="; putd iface; putS " fourcc="; putx32 fourcc
    putS " size="; putd w; putc 120; putd h; putS " interval="; putd interval

let private capture b s sender output message =
    let hnd = bufH message
    let owned = bufTakeFrom message sender = 1
    let p = if owned && bufLen message >= wireBytes then bufAtK hnd 0 wireBytes else kptrNull
    let mutable st = -22
    let mutable count = 0
    let mutable actual = 0
    let mutable fourcc = 0
    let mutable w = 0
    let mutable h = 0
    if not (kIsNull p) then
        fourcc <- kRd32 p 0<bytes>
        w <- kRd32 p 4<bytes>
        h <- kRd32 p 8<bytes>
        let interval = kRd32 p 12<bytes>
        let limit = kRd32 p 16<bytes>
        if b.Gone then st <- -19
        elif b.Failed then st <- -110
        elif endpointReceiverForSend output <= 0 then st <- -125
        elif limit > 0 && limit <= 120 && interval >= 0 then
            match selectMode s fourcc w h (intervalUnit interval) with
            | None -> ()
            | Some (struct (m, wanted)) ->
                let privacy = privacyStatus b s
                let struct (result, alt, frame, pay, ival) =
                    if privacy <> 0 then struct (privacy, 0, 0<bytes>, 0<bytes>, 0)
                    else negotiate b s m wanted
                st <- result
                if st = 0 then
                    actual <- ival
                    putS "[UVC] STREAM"; printMode b.Port s.Iface fourcc w h ival
                    putS (if s.Bulk then " bulk payload=" else " iso payload="); putd (int pay)
                    putS " alt="; putd alt; nl ()
                    let c = { Output = output; Mode = m; Interval = ival; Limit = limit; Capacity = frame
                              Buffer = 0<bufh>; Fill = 0<bytes>; Fid = -1; Broken = false; Ended = false; Count = 0 }
                    st <- pump b s c pay
                    count <- c.Count
        eventFields p st fourcc w h actual count 0
        if not (sendBuffer output hnd) then
            release hnd
            endpointCloseSend output |> ignore
    elif owned then release hnd

// Stream offers transfer a format catalog and delegated port tickets.
// The worker keeps its own descriptor state and sole USB transport grant.
type private Port =
    { RequestCtl: EndpointCtl; ClientSend: SendEndpoint; WorkerRecv: RecvEndpoint
      EventCtl: EndpointCtl; WorkerSend: SendEndpoint; ClientRecv: RecvEndpoint }

let private newPort () =
    let struct (rc, tx, rx) = endpointCreate 4
    let struct (ec, etx, erx) = endpointCreate 16
    { RequestCtl = rc; ClientSend = tx; WorkerRecv = rx; EventCtl = ec; WorkerSend = etx; ClientRecv = erx }

let private revoke (p: Port) =
    endpointRevoke p.RequestCtl |> ignore
    endpointRevoke p.EventCtl |> ignore

let private catalog (s: Stream) =
    let mutable size = header
    for m in s.Modes do size <- size + 20<bytes> + m.Intervals.Length * 4<bytes>
    let h = alloc size
    if h <> 0<bufh> then
        let p = bufAddrK h
        kZero p header
        let mutable off = header
        for m in s.Modes do
            kWr32 p off m.Fourcc
            kWr32 p (off + 4<bytes>) m.Width
            kWr32 p (off + 8<bytes>) m.Height
            kWr32 p (off + 12<bytes>) (int m.DefaultInterval)
            kWr32 p (off + 16<bytes>) (if m.Continuous then -3 else m.Intervals.Length)
            off <- off + 20<bytes>
            for v in m.Intervals do
                kWr32 p off (int v)
                off <- off + 4<bytes>
        let raw = bufRaw h
        bufFill raw (int size) (bufCap raw - int size) 0
        bufSetLen raw (int size)
    h

let private offer output consumer port (s: Stream) (p: Port) =
    let h = catalog s
    if h = 0<bufh> then false
    else
        let a = bufAtK h 0 wireBytes
        let tx = endpointMoveSend p.ClientSend consumer false
        let rx = endpointMoveRecv p.ClientRecv consumer false
        kWr64 a 0<bytes> (int64 tx)
        kWr64 a 8<bytes> (int64 rx)
        kWr32 a 20<bytes> port
        kWr32 a 24<bytes> s.Iface
        if int64 tx = 0L || int64 rx = 0L then
            release h
            false
        else
            if sendBuffer output h then true
            else
                release h
                false

let private openBus slot port request =
    let usb = ringBoundReaderIdentity (int request)
    let reply = ringCreateBoundMessages 16 usb (currentProcIdentity ()) * 1<ringh>
    { Slot = slot; Port = port; Request = request; Reply = reply; Io = alloc 64<bytes>
      Outstanding = 0; Gone = false; Failed = false }

let private closeBus (b: Bus) =
    release b.Io
    // Closing this completion ring frees queued messages, not bus-held DMA
    // references. The controller keeps those until its transfer retires.
    if b.Reply <> 0<ringh> then ringFree (int b.Reply)

let private cameraLoop (slot, port, request, sender, lifetime, streams: Stream[], ports: struct (RecvEndpoint * SendEndpoint)[]) =
    bufCapStrict ()
    let b = openBus slot port request
    if b.Reply <> 0<ringh> && b.Io <> 0<bufh> then
        let events = Array.map (fun struct (rx, _) -> endpointRecvEvent rx) ports
        let close = endpointRecvEvent lifetime
        let mutable online = true
        let stop = Wrap(close, fun word -> online <- false; word)
        while online && not b.Gone && not b.Failed do
            let mutable selected = -1
            let mutable live = 0
            let mutable evt = stop
            for i = 0 to ports.Length - 1 do
                let struct (rx, output) = ports.[i]
                let msg = endpointTryRecv rx
                if msg > 0 then
                    capture b streams.[i] sender output msg
                    selected <- i
                if msg <> -2 then
                    live <- live + 1
                    let index = i
                    evt <- Choose(evt, Wrap(events.[i], fun word -> selected <- index; word))
            if live = 0 then
                // App closure is not a disconnect. Keep the device's bound
                // USB writer idle until its dispatcher revokes this attachment.
                putS "[UVC] IDLE port="; putd port; nl ()
                syncUntil close deadlineNever |> ignore
                online <- false
            elif selected < 0 then
                let msg = syncUntil evt deadlineNever
                if msg > 0 && selected >= 0 then
                    let struct (_, output) = ports.[selected]
                    capture b streams.[selected] sender output msg
    if b.Gone then
        putS "[UVC] RETIRED port="; putd port; putS " outstanding="; putd b.Outstanding; nl ()
    closeBus b

let private attachedStreams (notice: UsbClassNotice) =
    let cfg = notice.Buffer
    let len = notice.Length
    let streams =
        if len >= 9 && len <= bufLen (bufRaw cfg) then parse cfg (len * 1<bytes>) notice.Speed
        else [||]
    release cfg
    streams

// Ordinary boot has no authority to start capture. Enumerate supported
// modes and read the physical shutter without PROBE/COMMIT, SET_INTERFACE
// or streaming transfers. A capture consumer instead receives startClass.
let private inventoryLoop notices =
    bufCapStrict ()
    let evt = endpointRecvEvent notices
    let mutable live = true
    while live do
        let word = syncUntil evt deadlineNever
        if word = ENDPOINT_CLOSED then live <- false
        elif word > 0 then
            match usbClassNotice notices word with
            | Some n when n.Kind = 1 ->
                let streams = attachedStreams n
                let slot = (n.Unit >>> 8) &&& 127
                if streams.Length > 0 && slot > 0 && n.Request <> 0 then
                    let b = openBus slot n.Root (n.Request * 1<ringh>)
                    for s in streams do
                        let state =
                            if s.PrivacyIndex = 0 then "unsupported"
                            elif b.Reply = 0<ringh> || b.Io = 0<bufh> then "unknown"
                            else
                                match privacyStatus b s with
                                | 0 -> "open"
                                | -13 -> "closed"
                                | _ -> "unknown"
                        putS "[UVC] CAMERA port="; putd n.Root; putS " if="; putd s.Iface
                        putS " modes="; putd (List.length s.Modes)
                        putS (if s.Bulk then " bulk" else " iso")
                        putS " privacy="; putS state; nl ()
                    closeBus b
            | Some n when n.Kind = 2 ->
                putS "[UVC] REMOVED port="; putd n.Root; nl ()
            | _ -> ()

let bootInventory notices =
    let wire pid =
        let input = endpointMoveRecv notices pid false
        if int64 input = 0L then None else Some input
    Proc.spawnWithEndpointWiring "uvc-inventory" 0 (heapSize 524288L<bytes>) 0L<bytes> wire inventoryLoop <> 0L<procidentity>

type private Camera = { Worker: ProcIdentity; Request: RingH; Lifetime: EndpointCtl; Ports: Port[] }

let private detach (cam: Camera) =
    endpointRevoke cam.Lifetime |> ignore
    for ep in cam.Ports do endpointRevoke ep.RequestCtl |> ignore

let private classLoop (notices, output, consumer) =
    bufCapStrict ()
    let cameras: Camera option[] = Array.zeroCreate 128
    let noticesOrClose = Choose (ReceiverClosed output, endpointRecvEvent notices)
    let mutable evt = noticesOrClose
    let mutable live = true
    while live do
        let word = syncUntil evt deadlineNever
        if word > 0 then
            match usbClassNotice notices word with
            | None -> ()
            | Some notice ->
                let slot = (notice.Unit >>> 8) &&& 127
                let req = notice.Request * 1<ringh>
                let previous = cameras.[slot]
                if notice.Kind = 2 then
                    match previous with
                    | Some old when old.Request = req -> detach old
                    | _ -> ()
                elif notice.Kind = 1 then
                    let streams = attachedStreams notice
                    // A previous worker holds the old per-slot transport;
                    // never hand it a replacement on slot reuse.
                    if slot > 0 && req <> 0<ringh> && streams.Length > 0 then
                        let ports = Array.init streams.Length (fun _ -> newPort ())
                        let struct (lifetime, _, remove) = endpointCreate 2
                        let wire identity =
                            let quit = endpointMoveRecv remove identity false
                            let child = Array.map (fun ep -> struct (endpointMoveRecv ep.WorkerRecv identity false, endpointMoveSend ep.WorkerSend identity false)) ports
                            if quit = 0L<recvendpoint> ||
                               Array.exists (fun struct (rx, tx) -> int64 rx = 0L || int64 tx = 0L) child ||
                               not (ringMoveBoundWriter (int req) identity) then None
                            else Some (slot, notice.Root, req, int (int64 consumer >>> 32), quit, streams, child)
                        let worker = Proc.spawnWithEndpointWiring "uvc-camera" 0 (heapSize 524288L<bytes>) 0L<bytes> wire cameraLoop
                        if worker = 0L<procidentity> then
                            endpointRevoke lifetime |> ignore
                            for ep in ports do revoke ep
                        else
                            match previous with
                            | Some old -> detach old
                            | None -> ()
                            for i = 0 to ports.Length - 1 do
                                if not (offer output consumer notice.Root streams.[i] ports.[i]) then revoke ports.[i]
                            cameras.[slot] <- Some { Worker = worker; Request = req; Lifetime = lifetime; Ports = ports }
        evt <- noticesOrClose
        for i = 1 to cameras.Length - 1 do
            match cameras.[i] with
            | Some cam when rtProcRetired cam.Worker ->
                // A surviving event receiver may still drain the last frames.
                detach cam
                cameras.[i] <- None
            | Some cam -> evt <- Choose (Wrap (Retired cam.Worker, fun _ -> 0), evt)
            | None -> ()
        live <- word <> ENDPOINT_CLOSED
    endpointCloseRecv notices |> ignore
    for entry in cameras do
        match entry with
        | Some cam ->
            detach cam
            for ep in cam.Ports do endpointRevoke ep.EventCtl |> ignore
        | None -> ()

let private barY i =
    match i with 0 -> 180 | 1 -> 162 | 2 -> 131 | 3 -> 112 | 4 -> 84 | 5 -> 65 | 6 -> 35 | _ -> 16
let private barCb i =
    match i with 0 -> 128 | 1 -> 44 | 2 -> 156 | 3 -> 72 | 4 -> 184 | 5 -> 100 | 6 -> 212 | _ -> 128
let private barCr i =
    match i with 0 -> 128 | 1 -> 142 | 2 -> 44 | 3 -> 58 | 4 -> 198 | 5 -> 212 | 6 -> 114 | _ -> 128

let private pattern w h seq x y =
    if y < 16 || y >= h - 16 then
        let row = if y < 16 then y else y - (h - 16)
        let bit = (seq >>> (15 - x * 16 / w)) &&& 1
        (if (if row >= 8 then 1 - bit else bit) = 1 then 235 else 16) ||| 0x808000
    elif y < 32 then
        let yy = 16 + x * 219 / (w - 1)
        let s = x * 64 / w
        yy ||| ((96 + s) <<< 8) ||| ((160 - s) <<< 16)
    else
        let mid = h / 2 - 8
        let mark = (seq % (w / 16)) * 16
        if y >= mid && y < mid + 16 && x >= mark && x < mark + 16 then 0x808080
        else
            let i = x * 8 / w
            barY i ||| (barCb i <<< 8) ||| (barCr i <<< 16)

let private verifyRaw h fourcc w height previous =
    let bpp = if fourcc = yuyv then 2 else 1
    let stride = w * bpp
    let head = bufAtK h (wireBytes + stride * 3) stride
    let mutable seq = 0
    for cell = 0 to 15 do
        let x = (cell * w + w / 2) / 16
        seq <- (seq <<< 1) ||| (if kRd8 head ((x * bpp) * 1<bytes>) >= 128 then 1 else 0)
    let mutable ok = seq <> previous
    let mutable y = 0
    while ok && y < height do
        let p = bufAtK h (wireBytes + y * stride) stride
        if kIsNull p then ok <- false
        else
            let mutable x = 0
            while ok && x < w do
                let a = pattern w height seq x y
                let off = (x * bpp) * 1<bytes>
                ok <- kRd8 p off = (a &&& 255)
                if bpp = 2 then
                    let b = pattern w height seq (x + 1) y
                    ok <- ok && kRd8 p (off + 1<bytes>) = ((a >>> 8) &&& 255) &&
                          kRd8 p (off + 2<bytes>) = (b &&& 255) && kRd8 p (off + 3<bytes>) = ((a >>> 16) &&& 255)
                x <- x + bpp
        if y &&& 7 = 7 then yield_ ()
        y <- y + 1
    if ok then seq else -1

let private verifyJpeg h n w height =
    let p = bufAtK h wireBytes n
    let mutable off = 2<bytes>
    let mutable valid = not (kIsNull p) && jpegEnds h (n * 1<bytes>)
    let mutable dimensions = false
    while valid && not dimensions && off + 4<bytes> <= n * 1<bytes> do
        let marker = kRd8 p (off + 1<bytes>)
        let size = (kRd8 p (off + 2<bytes>) * 256 + kRd8 p (off + 3<bytes>)) * 1<bytes>
        if kRd8 p off <> 255 || size < 2<bytes> || off + 2<bytes> + size > n * 1<bytes> then valid <- false
        elif marker = 0xC0 || marker = 0xC1 || marker = 0xC2 then
            dimensions <- size >= 8<bytes> && kRd8 p (off + 4<bytes>) = 8 &&
                          kRd8 p (off + 5<bytes>) * 256 + kRd8 p (off + 6<bytes>) = height &&
                          kRd8 p (off + 7<bytes>) * 256 + kRd8 p (off + 8<bytes>) = w
            valid <- dimensions
        off <- off + 2<bytes> + size
    valid && dimensions

type private Choice = { Fourcc: int; Width: int; Height: int; Interval: int }

type private TestClient =
    { Port: int; Iface: int; Request: SendEndpoint; Events: RecvEndpoint; Sender: int; Modes: Choice[]
      CountLimit: int; mutable Phase: int; mutable Sent: bool; mutable Count: int; mutable Last: int
      mutable Bad: bool; mutable Gone: bool }

let private choices h =
    let n = bufLen (bufRaw h) * 1<bytes>
    let p = bufAddrK h
    let mutable raw = None
    let mutable jpeg = None
    let mutable ir = []
    let mutable pos = header
    while pos + 20<bytes> <= n do
        let f = kRd32 p pos
        let w = kRd32 p (pos + 4<bytes>)
        let ht = kRd32 p (pos + 8<bytes>)
        let iv = kRd32 p (pos + 12<bytes>)
        let entries = abs (kRd32 p (pos + 16<bytes>))
        if w >= 64 && ht >= 32 then
            let m = { Fourcc = f; Width = w; Height = ht; Interval = iv }
            if f = mjpg && w = 640 && ht = 480 then jpeg <- Some m
            elif f = grey then ir <- m :: ir
            elif f = yuyv then
                match raw with
                | Some old when old.Width * old.Height <= w * ht -> ()
                | _ -> raw <- Some m
        pos <- pos + 20<bytes> + entries * 4<bytes>
    match raw, jpeg with
    | Some r, Some j -> [| r; j |]
    | Some r, None -> [| r |]
    | None, Some j -> [| j |]
    | _ -> ir |> List.rev |> List.toArray

let private testSubmit (c: TestClient) =
    let h = alloc header
    if h <> 0<bufh> then
        let p = bufAtK h 0 wireBytes
        let f = c.Modes.[max 0 c.Phase]
        // First ask for an unadvertised format on this exact connection.
        kWr32 p 0<bytes> (if c.Phase < 0 then 0 else f.Fourcc)
        kWr32 p 4<bytes> f.Width
        kWr32 p 8<bytes> f.Height
        // Ask for the nearest supported interval, not just the exact wire
        // value the device returned in its descriptor.
        kWr32 p 12<bytes> (f.Interval + 1)
        kWr32 p 16<bytes> c.CountLimit
        c.Sent <- sendBuffer c.Request h
        if not c.Sent then
            release h
            putS "[UVC] TEST FAIL request grant\n"
            c.Phase <- c.Modes.Length

let private testEvent (c: TestClient) h =
    let p = bufAtK (bufH h) 0 wireBytes
    let st = kRd32 p 4<bytes>
    let f = kRd32 p 8<bytes>
    let w = kRd32 p 12<bytes>
    let ht = kRd32 p 16<bytes>
    let interval = kRd32 p 20<bytes>
    let seq = kRd32 p 24<bytes>
    let n = kRd32 p 28<bytes>
    let mode = c.Modes.[max 0 c.Phase]
    if n > 0 then
        if c.Phase < 0 || w <> mode.Width || ht <> mode.Height || f <> mode.Fourcc || interval <> mode.Interval || seq <> c.Count || wireBytes + n <> bufLen h then c.Bad <- true
        elif f = mjpg then
            if not (verifyJpeg (bufH h) n w ht) then c.Bad <- true
        elif n = w * ht * (if f = yuyv then 2 else 1) then
            let seq = verifyRaw (bufH h) f w ht c.Last
            if seq < 0 then c.Bad <- true
            c.Last <- seq
        else c.Bad <- true
        c.Count <- c.Count + 1
        if c.Count = 1 && not c.Bad then
            putS "[UVC] TEST ACTIVE"; printMode c.Port c.Iface f w ht interval; nl ()
    else
        if c.Phase < 0 then
            let ok = st = -22 && seq = 0 && c.Count = 0 && not c.Bad
            putS (if ok then "[UVC] TEST DENIED" else "[UVC] TEST FAIL invalid mode")
            putS " port="; putd c.Port; putS " if="; putd c.Iface; nl ()
            c.Phase <- if ok then 0 else c.Modes.Length
            c.Sent <- false
        elif st = -19 then
            putS (if c.Bad || seq <> c.Count then "[UVC] TEST FAIL disconnect" else "[UVC] TEST GONE")
            printMode c.Port c.Iface f w ht interval
            putS " frames="; putd c.Count; nl ()
            c.Gone <- true
            c.Phase <- c.Modes.Length
        else
            let ok = st = 0 && not c.Bad && c.Count = c.CountLimit && seq = c.CountLimit
            putS (if ok then "[UVC] TEST PASS" else "[UVC] TEST FAIL")
            printMode c.Port c.Iface f w ht interval
            putS " frames="; putd c.Count; putS " status="; putd st; nl ()
            c.Phase <- c.Phase + 1
            c.Count <- 0
            c.Last <- -1
            c.Bad <- false
            c.Sent <- false
    release (bufH h)

let private testLoop (offers, count, cutPort) =
    bufCapStrict ()
    let mutable clients = []
    let mutable live = true
    let mutable cuts = if cutPort > 0 then 2 else 0
    let mutable stale = 0L<sendendpoint>
    let mutable reconnecting = false
    let offerEvent = EndpointReadable offers
    let mutable ready = offerEvent
    while live do
        syncUntil ready deadlineNever |> ignore
        let m = endpointTryRecv offers
        let mutable rebuild = m > 0
        if m = -2 then live <- false
        elif m > 0 && bufTakeFrom m (endpointSenderForRecv offers) = 1 then
            let a = bufAtK (bufH m) 0 wireBytes
            let modes = choices (bufH m)
            let port = kRd32 a 20<bytes>
            let request = kRd64 a 0<bytes> * 1L<sendendpoint>
            let events = kRd64 a 8<bytes> * 1L<recvendpoint>
            if endpointTrySend (int64 events * 1L<sendendpoint>) 0 <> -2 then
                putS "[UVC] TEST FAIL wrong-direction ticket accepted\n"
            if port = cutPort && reconnecting then
                putS (if endpointTrySend stale 0 = -2 then "[UVC] TEST STALE" else "[UVC] TEST FAIL stale request accepted")
                putS " port="; putd port; nl ()
                reconnecting <- false
            // Only one stream per physical camera is interrupted. An IR
            // sibling shares the same worker and cannot complete its
            // queued request after USB removal. Exercise all streams on
            // the final attachment and leave other cameras running.
            let cutting = cuts > 0 && port = cutPort
            if modes.Length > 0 && not (cutting && List.exists (fun c -> c.Port = port) clients) then
                let limit =
                    if cutting then
                        stale <- request
                        putS "[UVC] TEST ARMED port="; putd port; nl ()
                        120
                    else count
                clients <- { Port = port; Iface = kRd32 a 24<bytes>; Request = request; Events = events
                             Sender = endpointSenderForRecv events
                             Modes = modes; CountLimit = limit; Phase = -1; Count = 0; Last = -1
                             Sent = false; Bad = false; Gone = false } :: clients
            else
                endpointCloseSend request |> ignore
                endpointCloseRecv events |> ignore
            release (bufH m)
        let mutable closed = false
        let mutable blocked = Never
        for c in clients do
            if c.Sent then
                let r = endpointTryRecv c.Events
                if r > 0 then
                    if bufTakeFrom r c.Sender = 1 then testEvent c r
                    else
                        putS "[UVC] TEST FAIL frame grant not from stream\n"
                        c.Phase <- c.Modes.Length
                elif r = -2 then
                    putS "[UVC] TEST FAIL stream closed without terminal\n"
                    c.Phase <- c.Modes.Length
            if c.Phase < c.Modes.Length && not c.Sent then
                rebuild <- true
                let room = endpointSendRoom c.Request
                if room = 0 then blocked <- Choose (EndpointWritable (c.Request, 1), blocked)
                elif room < 0 then
                    putS "[UVC] TEST FAIL request closed\n"
                    c.Phase <- c.Modes.Length
                else
                    let epoch = bufGeneration ()
                    testSubmit c
                    if not c.Sent && c.Phase < c.Modes.Length then
                        blocked <- Choose (BuffersChanged epoch, blocked)
            if c.Phase = c.Modes.Length then
                if c.Gone && c.Request = stale then
                    cuts <- cuts - 1
                    reconnecting <- true
                endpointCloseSend c.Request |> ignore
                endpointCloseRecv c.Events |> ignore
                closed <- true
        if closed then clients <- List.filter (fun c -> c.Phase < c.Modes.Length) clients
        if closed || rebuild then
            ready <- Choose (offerEvent, blocked)
            for c in clients do
                if c.Sent then ready <- Choose (EndpointReadable c.Events, ready)

let startClass (notices: RecvEndpoint) (offers: SendEndpoint) (consumer: ProcIdentity) =
    if consumer = 0L<procidentity> || endpointReceiverForSend offers <> int (int64 consumer >>> 32) then false
    else
        let wire pid =
            let output = endpointMoveSend offers pid false
            let input = endpointMoveRecv notices pid false
            if int64 output = 0L || int64 input = 0L then None
            else Some (input, output, consumer)
        Proc.spawnWithEndpointWiring "uvc-class" 0 (heapSize 524288L<bytes>) 0L<bytes> wire classLoop <> 0L<procidentity>

// The boot test attaches just like any other stream consumer. The composer
// supplies its test settings and bus port, not a firmware or controller grant.
let bootCameraTest (notices: RecvEndpoint) count cutPort =
    if notices = 0L<recvendpoint> || count <= 0 || count > 9 then false
    else
        let struct (ctl, tx, rx) = endpointCreate 32
        if tx = 0L<sendendpoint> then false
        else
            let wire pid =
                let input = endpointMoveRecv rx pid false
                if int64 input = 0L then None else Some (input, count, cutPort)
            let client = Proc.spawnWithEndpointWiring "uvc-client" 0 (heapSize 262144L<bytes>) 0L<bytes> wire testLoop
            let started = startClass notices tx client
            if not started then endpointRevoke ctl |> ignore
            started
