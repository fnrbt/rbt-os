module Uvc

#if !HOST_TEST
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

let private allocOwned (n: int<bytes>) : OwnedBuf.OwnedBuf option =
    match OwnedBuf.allocZeroed n with
    | Ok b -> Some b
    | Error _ -> None
let private ownedHandle (b: OwnedBuf.OwnedBuf option) : BufH =
    match b with
    | Some o -> bufH (OwnedBuf.handle o)
    | None -> 0<bufh>
let private ownedPtr (b: OwnedBuf.OwnedBuf option) : KPtr =
    match b with
    | Some o -> OwnedBuf.ptr o
    | None -> kptrNull
let private header = wireBytes * 1<bytes>

// Zero-manual-free transfer: OwnedBuf.transfer grants the buffer to the
// receiver and marks our local anchor for boundary reclamation.
let private sendBuffer tx (buf: OwnedBuf.OwnedBuf) =
    let serial = endpointReceiverForSend tx
    if serial <= 0 || endpointSendRoom tx <= 0 then false
    else
        match OwnedBuf.transfer serial buf with
        | Ok raw -> endpointTrySendTo tx serial raw = 1
        | Error _ -> false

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
    { Slot: int; Port: int; Request: RingH; Reply: RingH; Io: OwnedBuf.OwnedBuf option
      mutable Outstanding: int; mutable Gone: bool; mutable Failed: bool }

let private writeUsb (b: Bus) msg op dci arg (n: int<bytes>) (data: OwnedBuf.OwnedBuf option) (off: int<bytes>) (results: OwnedBuf.OwnedBuf option) =
    let p = msgPayloadK msg
    kWr64 p 0<bytes> (int64 op)
    kWr64 p 8<bytes> (int64 ((b.Slot <<< 8) ||| dci))
    kWr64 p 16<bytes> arg
    kWr64 p 24<bytes> (int64 n)
    kWr64 p 32<bytes> (int64 (ownedHandle data))
    kWr64 p 40<bytes> (int64 b.Reply)
    kWr64 p 48<bytes> 0L
    kWr64 p 56<bytes> (int64 off)
    kWr64 p 64<bytes> (int64 (ownedHandle results))

let private postUsb (b: Bus) msg (data: OwnedBuf.OwnedBuf option) (results: OwnedBuf.OwnedBuf option) =
    let serial = ringReaderSerial (int b.Request)
    let share (o: OwnedBuf.OwnedBuf option) =
        match o with
        | None -> true
        | Some ob ->
            match OwnedBuf.share serial ob with
            | Ok _ -> true
            | Error _ -> false
    if serial <= 0 then
        b.Gone <- true
        false
    elif ringCapacity (int b.Request) - ringUsed (int b.Request) <= 1 then false
    elif not (share data) then false
    elif not (share results) then false
    else
        let sent = usbClassSend (int b.Request) msg
        if sent = 1 then
            b.Outstanding <- b.Outstanding + 1
            true
        else
            if sent = RING_CLOSED then b.Gone <- true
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
            writeUsb b m op dci arg n data 0<bytes> None
            if not (postUsb b m data None) then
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
    call b 10 0 setup size (if size > 0<bytes> then b.Io else None)

let private privacyStatus b (s: Stream) =
    if s.PrivacyIndex = 0 then 0
    else
        let st = control b true 0x81 0x1100 s.PrivacyIndex 1<bytes>
        if st <> 0 then st
        else
            match kRd8 (ownedPtr b.Io) 0<bytes> with
            | 0 -> 0
            | 1 -> -13
            | _ -> -71

let private setAlt b (s: Stream) alt = call b 11 0 (int64 (s.Iface ||| (alt <<< 8))) 0<bytes> None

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
    let p = ownedPtr b.Io
    kZero p n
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
      mutable Buffer: OwnedBuf.OwnedBuf option; mutable Fill: int<bytes>; mutable Fid: int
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
    if endpointSendRoom c.Output > 1 then
        match c.Buffer with
        | None -> ()
        | Some buf ->
            let mode = c.Mode
            let used = wireBytes + int c.Fill
            let raw = OwnedBuf.handle buf
            eventFields (OwnedBuf.ptr buf) 0 mode.Fourcc mode.Width mode.Height c.Interval c.Count (int c.Fill)
            bufFill raw used (bufCap raw - used) 0
            bufSetLen raw used
            if sendBuffer c.Output buf then
                c.Buffer <- None
                c.Count <- c.Count + 1
            OwnedBuf.markBoundary ()

let private jpegEnds (buf: OwnedBuf.OwnedBuf) n =
    if n < 4<bytes> then false
    else
        let p = OwnedBuf.ptr buf
        not (kIsNull p) && kRd16 p header = 0xD8FF && kRd16 p (header + n - 2<bytes>) = 0xD9FF

let private finishFrame (c: Capture) =
    match c.Buffer with
    | Some buf when not c.Broken && c.Count < c.Limit &&
                    (if c.Mode.Fourcc = mjpg then jpegEnds buf c.Fill else c.Fill = c.Capacity) ->
        publish c
    | _ -> ()
    c.Ended <- true

// Zero-copy packet ingestion into cleaner-backed OwnedBuf frame slot (0 manual frees).
let private consumePayload (c: Capture) (srcOpt: OwnedBuf.OwnedBuf option) (off: int<bytes>) (n: int<bytes>) =
    match srcOpt with
    | None -> c.Broken <- true
    | Some src when n > 0<bytes> && c.Count < c.Limit ->
        let p = bufAtK (bufH (OwnedBuf.handle src)) (int off) (int n)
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
                        if Option.isNone c.Buffer then c.Buffer <- allocOwned (header + c.Capacity)
                        match c.Buffer with
                        | Some dst when OwnedBuf.copyFromPtr dst (header + c.Fill) (kAdd p len) body ->
                            c.Fill <- c.Fill + body
                        | _ -> c.Broken <- true
                    if flags &&& 2 <> 0 then finishFrame c
    | _ -> ()

type private Transfer =
    { Message: int; Data: OwnedBuf.OwnedBuf option; Offset: int<bytes>; Results: OwnedBuf.OwnedBuf option; mutable Busy: bool }

let private transfer bulk pay =
    let data = allocOwned (if bulk then 2 * pay else packets * isoStride)
    let offset =
        match data with
        | Some d when bulk ->
            let dma = OwnedBuf.dmaAddr d
            let room = (65536 - int (dmaRaw dma &&& 65535L)) * 1<bytes>
            if room < pay then room else 0<bytes>
        | _ -> 0<bytes>
    { Message = usbClassAlloc (); Data = data; Offset = offset
      Results = (if bulk then None else allocOwned (packets * 8<bytes>)); Busy = false }

let private submit b (t: Transfer) dci bulk pay =
    if t.Message <> 0 && Option.isSome t.Data && (bulk || Option.isSome t.Results) then
        if bulk then writeUsb b t.Message 12 dci (int64 pay) 0<bytes> t.Data t.Offset None
        else writeUsb b t.Message 14 dci (int64 packets) isoStride t.Data 0<bytes> t.Results
        t.Busy <- postUsb b t.Message t.Data t.Results
        t.Busy
    else false

let private dataDone (c: Capture) (t: Transfer) bulk =
    if bulk then
        let n = int (kRd64 (msgPayloadK t.Message) 24<bytes>) * 1<bytes>
        consumePayload c t.Data t.Offset n
    else
        let p = ownedPtr t.Results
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
    let stop = call b 15 dci 0L 0<bytes> None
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
    c.Buffer <- None
    OwnedBuf.markBoundary ()
    if b.Gone then -19 elif status <> 0 then status elif stop <> 0 then stop else idle

let private printMode port iface fourcc w h interval =
    putS " port="; putd port; putS " if="; putd iface; putS " fourcc="; putx32 fourcc
    putS " size="; putd w; putc 120; putd h; putS " interval="; putd interval

let private capture b s sender output message =
    match OwnedBuf.takeFrom message sender 0<bytes> with
    | Error _ -> ()
    | Ok reqBuf ->
        let p = if int (OwnedBuf.length reqBuf) >= wireBytes then OwnedBuf.ptr reqBuf else kptrNull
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
                                  Buffer = None; Fill = 0<bytes>; Fid = -1; Broken = false; Ended = false; Count = 0 }
                        st <- pump b s c pay
                        count <- c.Count
            eventFields p st fourcc w h actual count 0
            if not (sendBuffer output reqBuf) then
                endpointCloseSend output |> ignore
        OwnedBuf.markBoundary ()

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

let private catalog (s: Stream) : OwnedBuf.OwnedBuf option =
    let mutable size = header
    for m in s.Modes do size <- size + 20<bytes> + m.Intervals.Length * 4<bytes>
    match OwnedBuf.allocZeroed size with
    | Error _ -> None
    | Ok buf ->
        let p = OwnedBuf.ptr buf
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
        let raw = OwnedBuf.handle buf
        bufFill raw (int size) (bufCap raw - int size) 0
        bufSetLen raw (int size)
        Some buf

let private offer output consumer port (s: Stream) (p: Port) =
    match catalog s with
    | None -> false
    | Some buf ->
        let a = OwnedBuf.ptr buf
        let tx = endpointMoveSend p.ClientSend consumer false
        let rx = endpointMoveRecv p.ClientRecv consumer false
        kWr64 a 0<bytes> (int64 tx)
        kWr64 a 8<bytes> (int64 rx)
        kWr32 a 20<bytes> port
        kWr32 a 24<bytes> s.Iface
        if int64 tx = 0L || int64 rx = 0L then
            OwnedBuf.markBoundary ()
            false
        else
            sendBuffer output buf

let private openBus slot port request =
    let usb = ringBoundReaderIdentity (int request)
    let reply = ringCreateBoundMessages 16 usb (currentProcIdentity ()) * 1<ringh>
    { Slot = slot; Port = port; Request = request; Reply = reply; Io = allocOwned 64<bytes>
      Outstanding = 0; Gone = false; Failed = false }

let private closeBus (b: Bus) =
    if b.Reply <> 0<ringh> then ringFree (int b.Reply)
    OwnedBuf.markBoundary ()

let private cameraLoop (slot, port, request, sender, lifetime, streams: Stream[], ports: struct (RecvEndpoint * SendEndpoint)[]) =
    bufCapStrict ()
    let b = openBus slot port request
    if b.Reply <> 0<ringh> && Option.isSome b.Io then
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
    OwnedBuf.markBoundary ()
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
                            elif b.Reply = 0<ringh> || Option.isNone b.Io then "unknown"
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

let uvcHeapBytes : int64<bytes> = 196608L<bytes>
let uvcStackBytes : int64<bytes> = 24576L<bytes>

let bootInventory notices =
    let wire pid =
        let input = endpointMoveRecv notices pid false
        if int64 input = 0L then None else Some input
    Proc.spawnWithEndpointWiring "uvc-inventory" 0 (heapSize uvcHeapBytes) uvcStackBytes wire inventoryLoop <> 0L<procidentity>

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
                        let worker = Proc.spawnWithEndpointWiring "uvc-camera" 0 (heapSize uvcHeapBytes) uvcStackBytes wire cameraLoop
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

let private verifyJpeg (evtBuf: OwnedBuf.OwnedBuf) n w height =
    let p = bufAtK (bufH (OwnedBuf.handle evtBuf)) wireBytes n
    let mutable off = 2<bytes>
    let mutable valid = not (kIsNull p) && jpegEnds evtBuf (n * 1<bytes>)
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
    match OwnedBuf.allocZeroed header with
    | Error _ -> ()
    | Ok buf ->
        let p = OwnedBuf.ptr buf
        let f = c.Modes.[max 0 c.Phase]
        kWr32 p 0<bytes> (if c.Phase < 0 then 0 else f.Fourcc)
        kWr32 p 4<bytes> f.Width
        kWr32 p 8<bytes> f.Height
        kWr32 p 12<bytes> (f.Interval + 1)
        kWr32 p 16<bytes> c.CountLimit
        c.Sent <- sendBuffer c.Request buf
        if not c.Sent then
            OwnedBuf.markBoundary ()
            putS "[UVC] TEST FAIL request grant\n"
            c.Phase <- c.Modes.Length

let private testEvent (c: TestClient) (evtBuf: OwnedBuf.OwnedBuf) =
    let h = OwnedBuf.handle evtBuf
    let p = OwnedBuf.ptr evtBuf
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
            if not (verifyJpeg evtBuf n w ht) then c.Bad <- true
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
    OwnedBuf.markBoundary ()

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
        elif m > 0 then
            match OwnedBuf.takeFrom m (endpointSenderForRecv offers) 0<bytes> with
            | Error _ -> ()
            | Ok offerBuf ->
                let a = OwnedBuf.ptr offerBuf
                let modes = choices (bufH (OwnedBuf.handle offerBuf))
                let port = kRd32 a 20<bytes>
                let request = kRd64 a 0<bytes> * 1L<sendendpoint>
                let events = kRd64 a 8<bytes> * 1L<recvendpoint>
                if endpointTrySend (int64 events * 1L<sendendpoint>) 0 <> -2 then
                    putS "[UVC] TEST FAIL wrong-direction ticket accepted\n"
                if port = cutPort && reconnecting then
                    putS (if endpointTrySend stale 0 = -2 then "[UVC] TEST STALE" else "[UVC] TEST FAIL stale request accepted")
                    putS " port="; putd port; nl ()
                    reconnecting <- false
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
                OwnedBuf.markBoundary ()
        let mutable closed = false
        let mutable blocked = Never
        for c in clients do
            if c.Sent then
                let r = endpointTryRecv c.Events
                if r > 0 then
                    match OwnedBuf.takeFrom r c.Sender 0<bytes> with
                    | Ok evtBuf -> testEvent c evtBuf
                    | Error _ ->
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
        Proc.spawnWithEndpointWiring "uvc-class" 0 (heapSize uvcHeapBytes) uvcStackBytes wire classLoop <> 0L<procidentity>

let bootCameraTest (notices: RecvEndpoint) count cutPort =
    if notices = 0L<recvendpoint> || count <= 0 || count > 9 then false
    else
        let struct (ctl, tx, rx) = endpointCreate 32
        if tx = 0L<sendendpoint> then false
        else
            let wire pid =
                let input = endpointMoveRecv rx pid false
                if int64 input = 0L then None else Some (input, count, cutPort)
            let client = Proc.spawnWithEndpointWiring "uvc-client" 0 (heapSize uvcHeapBytes) uvcStackBytes wire testLoop
            let started = startClass notices tx client
            if not started then endpointRevoke ctl |> ignore
            started
#endif

// ============================================================================
// Pure-F# USB UVC 1.5 Video Class Driver Core (Zero-Copy Rbt.Pipe Capture)
// ============================================================================
// Parses real USB Configuration / IAD (0x0B, class 0x0E) / VC (0x01) / VS (0x02)
// descriptor trees, encodes/decodes UVC 1.0/1.1/1.5 (26/34/48-byte) VS_PROBE /
// VS_COMMIT control payloads, and parses UVC payload headers (FID/EOF/PTS/SCR/ERR)
// directly into shared zero-copy Rbt.Pipe ring slots with 0 intermediate copies.

// ---- USB / UVC 1.5 descriptor constants ------------------------------------

[<Literal>]
let USB_DESC_CONFIG = 0x02
[<Literal>]
let USB_DESC_INTERFACE = 0x04
[<Literal>]
let USB_DESC_ENDPOINT = 0x05
[<Literal>]
let USB_DESC_IAD = 0x0B
[<Literal>]
let USB_DESC_CS_INTERFACE = 0x24
[<Literal>]
let USB_DESC_SS_EP_COMP = 0x30

[<Literal>]
let USB_CLASS_VIDEO = 0x0E
[<Literal>]
let UVC_SUBCLASS_VIDEOCONTROL = 0x01
[<Literal>]
let UVC_SUBCLASS_VIDEOSTREAMING = 0x02
[<Literal>]
let UVC_SUBCLASS_INTERFACE_COLLECTION = 0x03

// Class-specific VC interface descriptor subtypes
[<Literal>]
let UVC_VC_HEADER = 0x01
[<Literal>]
let UVC_VC_INPUT_TERMINAL = 0x02
[<Literal>]
let UVC_VC_OUTPUT_TERMINAL = 0x03
[<Literal>]
let UVC_VC_SELECTOR_UNIT = 0x04
[<Literal>]
let UVC_VC_PROCESSING_UNIT = 0x05

// Class-specific VS interface descriptor subtypes
[<Literal>]
let UVC_VS_INPUT_HEADER = 0x01
[<Literal>]
let UVC_VS_FORMAT_UNCOMPRESSED = 0x04
[<Literal>]
let UVC_VS_FRAME_UNCOMPRESSED = 0x05
[<Literal>]
let UVC_VS_FORMAT_MJPEG = 0x06
[<Literal>]
let UVC_VS_FRAME_MJPEG = 0x07

// UVC terminal types
[<Literal>]
let UVC_TT_STREAMING = 0x0101
[<Literal>]
let UVC_ITT_CAMERA = 0x0201

// UVC request & control selectors
[<Literal>]
let UVC_REQ_SET_CUR = 0x01
[<Literal>]
let UVC_REQ_GET_CUR = 0x81
[<Literal>]
let UVC_REQ_GET_MIN = 0x82
[<Literal>]
let UVC_REQ_GET_MAX = 0x83
[<Literal>]
let UVC_REQ_GET_DEF = 0x87

[<Literal>]
let UVC_VS_PROBE_CONTROL = 0x01
[<Literal>]
let UVC_VS_COMMIT_CONTROL = 0x02

// UVC payload header bmHeaderInfo bits (UVC 1.5 §2.4.3.3)
[<Literal>]
let UVC_HDR_FID = 0x01
[<Literal>]
let UVC_HDR_EOF = 0x02
[<Literal>]
let UVC_HDR_PTS = 0x04
[<Literal>]
let UVC_HDR_SCR = 0x08
[<Literal>]
let UVC_HDR_RES = 0x10
[<Literal>]
let UVC_HDR_STI = 0x20
[<Literal>]
let UVC_HDR_ERR = 0x40
[<Literal>]
let UVC_HDR_EOH = 0x80

// Canonical FourCC values
[<Literal>]
let UVC_FOURCC_YUY2 = 0x32595559
[<Literal>]
let UVC_FOURCC_NV12 = 0x3231564E
[<Literal>]
let UVC_FOURCC_MJPEG = 0x47504A4D

// ---- Parsed UVC 1.5 descriptor model ---------------------------------------

type UvcIadDesc =
    { FirstInterface: int
      InterfaceCount: int
      FunctionClass: int
      FunctionSubClass: int
      FunctionProtocol: int }

type UvcTerminalDesc =
    { TerminalId: int
      TerminalType: int
      AssocTerminal: int
      SourceId: int
      IsInput: bool
      HasPrivacyControl: bool }

type UvcProcessingUnitDesc =
    { UnitId: int
      SourceId: int
      MaxMultiplier: int
      ControlsMask: int }

type UvcFormatDesc =
    { FormatIndex: int
      Fourcc: int
      BitsPerPixel: int
      IsMjpeg: bool
      NumFrames: int }

type UvcFrameDesc =
    { FormatIndex: int
      FrameIndex: int
      Fourcc: int
      Width: int
      Height: int
      MaxFrameBytes: int
      DefaultInterval100ns: int
      Fps: int }

type UvcAltEndpoint =
    { AltSetting: int
      EndpointNum: int
      IsBulk: bool
      MaxPacketBytes: int }

type UvcDeviceDesc =
    { Valid: bool
      BcdUvc: int
      ClockFrequency: int
      VcInterface: int
      VsInterface: int
      EndpointNum: int
      TerminalLink: int
      Iad: UvcIadDesc option
      Terminals: UvcTerminalDesc[]
      ProcessingUnits: UvcProcessingUnitDesc[]
      Formats: UvcFormatDesc[]
      Frames: UvcFrameDesc[]
      Alts: UvcAltEndpoint[] }

let private appendArray (arr: 'T[]) (item: 'T) : 'T[] =
    let n = arr.Length
    let next = Array.zeroCreate<'T> (n + 1)
    for i = 0 to n - 1 do next.[i] <- arr.[i]
    next.[n] <- item
    next

let private guidFourcc (p: KPtr) (bpp: int) : int =
    // Standard Microsoft/UVC Media Subtype GUID tail:
    //   0000-0010-8000-00AA00389B71 => d1=fourcc, d2=0x00100000, d3+d4=0x719B3800AA000080L
    let d1 = kRd32 p 5<bytes>
    let d2 = kRd32 p 9<bytes>
    let tail = kRd64 p 13<bytes>
    if d2 <> 0x00100000 || tail <> 0x719B3800AA000080L then 0
    elif d1 = UVC_FOURCC_YUY2 && bpp = 16 then UVC_FOURCC_YUY2
    elif d1 = UVC_FOURCC_NV12 && bpp = 12 then UVC_FOURCC_NV12
    else 0

/// Parse a real USB Configuration descriptor buffer containing IAD (class 0x0E),
/// Video Control (VC 0x01: header, input/output terminals, processing unit),
/// Video Streaming (VS 0x02: input header, uncompressed YUY2/NV12 & MJPEG
/// format/frame descriptors, and isoch/bulk endpoints).
let parseConfigDescriptors (buf: KPtr) (totalLen: int) : UvcDeviceDesc =
    let mutable iad : UvcIadDesc option = None
    let mutable bcdUvc = 0
    let mutable clockFreq = 0
    let mutable vcIf = -1
    let mutable vsIf = -1
    let mutable vsEp = 0
    let mutable vsTermLink = 0
    let mutable terminals : UvcTerminalDesc[] = [||]
    let mutable pus : UvcProcessingUnitDesc[] = [||]
    let mutable formats : UvcFormatDesc[] = [||]
    let mutable frames : UvcFrameDesc[] = [||]
    let mutable alts : UvcAltEndpoint[] = [||]

    let mutable curIf = -1
    let mutable curAlt = 0
    let mutable curClass = 0
    let mutable curSubClass = 0
    let mutable curFmtIdx = 0
    let mutable curFourcc = 0
    let mutable lastAltIdx = -1

    let mutable pos = 0
    while not (kIsNull buf) && pos + 2 <= totalLen do
        let p = kAdd buf (pos * 1<bytes>)
        let dLen = kRd8 p 0<bytes>
        let dType = kRd8 p 1<bytes>
        if dLen < 2 || pos + dLen > totalLen then
            pos <- totalLen
        else
            if dType <> USB_DESC_SS_EP_COMP then lastAltIdx <- -1
            if dType = USB_DESC_IAD && dLen >= 8 then
                let fnCls = kRd8 p 4<bytes>
                let fnSub = kRd8 p 5<bytes>
                if fnCls = USB_CLASS_VIDEO then
                    iad <- Some
                        { FirstInterface = kRd8 p 2<bytes>
                          InterfaceCount = kRd8 p 3<bytes>
                          FunctionClass = fnCls
                          FunctionSubClass = fnSub
                          FunctionProtocol = kRd8 p 6<bytes> }
            elif dType = USB_DESC_INTERFACE && dLen >= 9 then
                curIf <- kRd8 p 2<bytes>
                curAlt <- kRd8 p 3<bytes>
                curClass <- kRd8 p 5<bytes>
                curSubClass <- kRd8 p 6<bytes>
                curFmtIdx <- 0
                curFourcc <- 0
                if curClass = USB_CLASS_VIDEO && curSubClass = UVC_SUBCLASS_VIDEOCONTROL && vcIf < 0 then
                    vcIf <- curIf
                elif curClass = USB_CLASS_VIDEO && curSubClass = UVC_SUBCLASS_VIDEOSTREAMING && vsIf < 0 then
                    vsIf <- curIf
            elif dType = USB_DESC_CS_INTERFACE && dLen >= 3 && curClass = USB_CLASS_VIDEO then
                let sub = kRd8 p 2<bytes>
                if curSubClass = UVC_SUBCLASS_VIDEOCONTROL then
                    if sub = UVC_VC_HEADER && dLen >= 12 then
                        bcdUvc <- kRd16 p 3<bytes>
                        clockFreq <- kRd32 p 7<bytes>
                        let nVs = kRd8 p 11<bytes>
                        if nVs > 0 && dLen >= 12 + nVs && vsIf < 0 then
                            vsIf <- kRd8 p 12<bytes>
                    elif sub = UVC_VC_INPUT_TERMINAL && dLen >= 8 then
                        let tid = kRd8 p 3<bytes>
                        let ttype = kRd16 p 4<bytes>
                        let assoc = kRd8 p 6<bytes>
                        let mutable hasPrivacy = false
                        if ttype = UVC_ITT_CAMERA && dLen >= 18 then
                            let ctlSize = kRd8 p 14<bytes>
                            if ctlSize >= 3 && 15 + ctlSize <= dLen then
                                // CT_PRIVACY_CONTROL is bit 18 -> byte 2 bit 2 (offset 17, mask 0x04)
                                hasPrivacy <- (kRd8 p 17<bytes> &&& 0x04) <> 0
                        terminals <- appendArray terminals
                            { TerminalId = tid; TerminalType = ttype; AssocTerminal = assoc
                              SourceId = 0; IsInput = true; HasPrivacyControl = hasPrivacy }
                    elif sub = UVC_VC_OUTPUT_TERMINAL && dLen >= 9 then
                        let tid = kRd8 p 3<bytes>
                        let ttype = kRd16 p 4<bytes>
                        let assoc = kRd8 p 6<bytes>
                        let srcId = kRd8 p 7<bytes>
                        terminals <- appendArray terminals
                            { TerminalId = tid; TerminalType = ttype; AssocTerminal = assoc
                              SourceId = srcId; IsInput = false; HasPrivacyControl = false }
                    elif sub = UVC_VC_PROCESSING_UNIT && dLen >= 10 then
                        let uid = kRd8 p 3<bytes>
                        let srcId = kRd8 p 4<bytes>
                        let maxMul = kRd16 p 5<bytes>
                        let ctlSize = kRd8 p 7<bytes>
                        let mutable mask = 0
                        if ctlSize >= 1 && dLen >= 9 then mask <- kRd8 p 8<bytes>
                        if ctlSize >= 2 && dLen >= 10 then mask <- mask ||| (kRd8 p 9<bytes> <<< 8)
                        pus <- appendArray pus
                            { UnitId = uid; SourceId = srcId; MaxMultiplier = maxMul; ControlsMask = mask }
                elif curSubClass = UVC_SUBCLASS_VIDEOSTREAMING && curAlt = 0 then
                    if sub = UVC_VS_INPUT_HEADER && dLen >= 13 then
                        vsEp <- kRd8 p 6<bytes>
                        vsTermLink <- kRd8 p 8<bytes>
                    elif sub = UVC_VS_FORMAT_UNCOMPRESSED && dLen >= 27 then
                        let fmtIdx = kRd8 p 3<bytes>
                        let numFrames = kRd8 p 4<bytes>
                        let bpp = kRd8 p 21<bytes>
                        let fourcc = guidFourcc p bpp
                        if fmtIdx > 0 && fourcc <> 0 then
                            curFmtIdx <- fmtIdx
                            curFourcc <- fourcc
                            formats <- appendArray formats
                                { FormatIndex = fmtIdx; Fourcc = fourcc; BitsPerPixel = bpp
                                  IsMjpeg = false; NumFrames = numFrames }
                        else
                            curFmtIdx <- 0
                            curFourcc <- 0
                    elif sub = UVC_VS_FORMAT_MJPEG && dLen >= 11 then
                        let fmtIdx = kRd8 p 3<bytes>
                        let numFrames = kRd8 p 4<bytes>
                        if fmtIdx > 0 then
                            curFmtIdx <- fmtIdx
                            curFourcc <- UVC_FOURCC_MJPEG
                            formats <- appendArray formats
                                { FormatIndex = fmtIdx; Fourcc = UVC_FOURCC_MJPEG; BitsPerPixel = 0
                                  IsMjpeg = true; NumFrames = numFrames }
                    elif (sub = UVC_VS_FRAME_UNCOMPRESSED || sub = UVC_VS_FRAME_MJPEG) && dLen >= 26 && curFmtIdx > 0 then
                        let frameIdx = kRd8 p 3<bytes>
                        let w = kRd16 p 5<bytes>
                        let h = kRd16 p 7<bytes>
                        let maxBuf = kRd32 p 17<bytes>
                        let defInterval = kRd32 p 21<bytes>
                        if frameIdx > 0 && w > 0 && h > 0 && defInterval > 0 then
                            let fps = 10000000 / defInterval
                            let frameBytes =
                                if maxBuf > 0 then maxBuf
                                elif curFourcc = UVC_FOURCC_NV12 then w * h * 3 / 2
                                else w * h * 2
                            frames <- appendArray frames
                                { FormatIndex = curFmtIdx; FrameIndex = frameIdx; Fourcc = curFourcc
                                  Width = w; Height = h; MaxFrameBytes = frameBytes
                                  DefaultInterval100ns = defInterval; Fps = fps }
            elif dType = USB_DESC_ENDPOINT && dLen >= 7 && curClass = USB_CLASS_VIDEO && curSubClass = UVC_SUBCLASS_VIDEOSTREAMING then
                let epAddr = kRd8 p 2<bytes>
                let attr = kRd8 p 3<bytes> &&& 0x03
                let rawMaxPkt = kRd16 p 4<bytes>
                let mult = ((rawMaxPkt >>> 11) &&& 0x03) + 1
                let maxPkt = (rawMaxPkt &&& 0x07FF) * mult
                if (epAddr &&& 0x80) <> 0 && (attr = 1 || attr = 2) then
                    if vsEp = 0 then vsEp <- epAddr
                    alts <- appendArray alts
                        { AltSetting = curAlt; EndpointNum = epAddr
                          IsBulk = (attr = 2); MaxPacketBytes = maxPkt }
                    lastAltIdx <- alts.Length - 1
            elif dType = USB_DESC_SS_EP_COMP && dLen >= 6 && lastAltIdx >= 0 then
                let ssBytes = kRd16 p 4<bytes>
                if ssBytes > 0 then
                    let prev = alts.[lastAltIdx]
                    alts.[lastAltIdx] <- { prev with MaxPacketBytes = ssBytes }
                lastAltIdx <- -1
            pos <- pos + dLen

    let valid = bcdUvc >= 0x0100 && vcIf >= 0 && vsIf >= 0 && formats.Length > 0 && frames.Length > 0
    { Valid = valid
      BcdUvc = bcdUvc
      ClockFrequency = clockFreq
      VcInterface = vcIf
      VsInterface = vsIf
      EndpointNum = vsEp
      TerminalLink = vsTermLink
      Iad = iad
      Terminals = terminals
      ProcessingUnits = pus
      Formats = formats
      Frames = frames
      Alts = alts }

let findFrameMode (desc: UvcDeviceDesc) (fourcc: int) (width: int) (height: int) : UvcFrameDesc option =
    let mutable found = None
    let mutable i = 0
    while i < desc.Frames.Length && Option.isNone found do
        let f = desc.Frames.[i]
        if f.Fourcc = fourcc && f.Width = width && f.Height = height then
            found <- Some f
        i <- i + 1
    found

// ---- UVC 1.0 / 1.1 / 1.5 VS_PROBE_CONTROL & VS_COMMIT_CONTROL --------------

type UvcStreamControl =
    { BmHint: int
      FormatIndex: int
      FrameIndex: int
      FrameInterval: int
      KeyFrameRate: int
      PFrameRate: int
      CompQuality: int
      CompWindowSize: int
      Delay: int
      MaxVideoFrameSize: int
      MaxPayloadTransferSize: int
      // UVC 1.1+ (bytes 26..33)
      ClockFrequency: int
      FramingInfo: int
      PreferedVersion: int
      MinVersion: int
      MaxVersion: int
      // UVC 1.5+ (bytes 34..47)
      Usage: int
      BitDepthLuma: int
      Settings: int
      MaxNumberOfRefFramesPlus1: int
      RateControlModes: int
      LayoutPerStream: int64 }

let uvcControlStructSize (bcdUvc: int) : int =
    if bcdUvc >= 0x0150 then 48
    elif bcdUvc >= 0x0110 then 34
    else 26

let defaultStreamControl (fmtIdx: int) (frameIdx: int) (interval100ns: int) (maxFrameSize: int) (maxPayloadSize: int) : UvcStreamControl =
    { BmHint = 0x0001 // dwFrameInterval hint
      FormatIndex = fmtIdx
      FrameIndex = frameIdx
      FrameInterval = interval100ns
      KeyFrameRate = 0
      PFrameRate = 0
      CompQuality = 0
      CompWindowSize = 0
      Delay = 0
      MaxVideoFrameSize = maxFrameSize
      MaxPayloadTransferSize = maxPayloadSize
      ClockFrequency = 48000000
      FramingInfo = 0x03 // FID + EOF required
      PreferedVersion = 1
      MinVersion = 1
      MaxVersion = 1
      Usage = 0
      BitDepthLuma = 8
      Settings = 0
      MaxNumberOfRefFramesPlus1 = 0
      RateControlModes = 0
      LayoutPerStream = 0L }

let encodeProbeCommit (dst: KPtr) (bcdUvc: int) (c: UvcStreamControl) : int =
    let sz = uvcControlStructSize bcdUvc
    if kIsNull dst then 0
    else
        kZero dst (sz * 1<bytes>)
        kWr16 dst 0<bytes> c.BmHint
        kWr8 dst 2<bytes> c.FormatIndex
        kWr8 dst 3<bytes> c.FrameIndex
        kWr32 dst 4<bytes> c.FrameInterval
        kWr16 dst 8<bytes> c.KeyFrameRate
        kWr16 dst 10<bytes> c.PFrameRate
        kWr16 dst 12<bytes> c.CompQuality
        kWr16 dst 14<bytes> c.CompWindowSize
        kWr16 dst 16<bytes> c.Delay
        kWr32 dst 18<bytes> c.MaxVideoFrameSize
        kWr32 dst 22<bytes> c.MaxPayloadTransferSize
        if sz >= 34 then
            kWr32 dst 26<bytes> c.ClockFrequency
            kWr8 dst 30<bytes> c.FramingInfo
            kWr8 dst 31<bytes> c.PreferedVersion
            kWr8 dst 32<bytes> c.MinVersion
            kWr8 dst 33<bytes> c.MaxVersion
        if sz >= 48 then
            kWr8 dst 34<bytes> c.Usage
            kWr8 dst 35<bytes> c.BitDepthLuma
            kWr8 dst 36<bytes> c.Settings
            kWr8 dst 37<bytes> c.MaxNumberOfRefFramesPlus1
            kWr16 dst 38<bytes> c.RateControlModes
            kWr64 dst 40<bytes> c.LayoutPerStream
        sz

let decodeProbeCommit (src: KPtr) (bcdUvc: int) (len: int) : UvcStreamControl option =
    let need = uvcControlStructSize bcdUvc
    if kIsNull src || len < need then None
    else
        let clockFreq = if need >= 34 then kRd32 src 26<bytes> else 0
        let framingInfo = if need >= 34 then kRd8 src 30<bytes> else 0
        let prefVer = if need >= 34 then kRd8 src 31<bytes> else 0
        let minVer = if need >= 34 then kRd8 src 32<bytes> else 0
        let maxVer = if need >= 34 then kRd8 src 33<bytes> else 0
        let usage = if need >= 48 then kRd8 src 34<bytes> else 0
        let bitDepth = if need >= 48 then kRd8 src 35<bytes> else 0
        let settings = if need >= 48 then kRd8 src 36<bytes> else 0
        let maxRef = if need >= 48 then kRd8 src 37<bytes> else 0
        let rcModes = if need >= 48 then kRd16 src 38<bytes> else 0
        let layout = if need >= 48 then kRd64 src 40<bytes> else 0L
        Some
            { BmHint = kRd16 src 0<bytes>
              FormatIndex = kRd8 src 2<bytes>
              FrameIndex = kRd8 src 3<bytes>
              FrameInterval = kRd32 src 4<bytes>
              KeyFrameRate = kRd16 src 8<bytes>
              PFrameRate = kRd16 src 10<bytes>
              CompQuality = kRd16 src 12<bytes>
              CompWindowSize = kRd16 src 14<bytes>
              Delay = kRd16 src 16<bytes>
              MaxVideoFrameSize = kRd32 src 18<bytes>
              MaxPayloadTransferSize = kRd32 src 22<bytes>
              ClockFrequency = clockFreq
              FramingInfo = framingInfo
              PreferedVersion = prefVer
              MinVersion = minVer
              MaxVersion = maxVer
              Usage = usage
              BitDepthLuma = bitDepth
              Settings = settings
              MaxNumberOfRefFramesPlus1 = maxRef
              RateControlModes = rcModes
              LayoutPerStream = layout }

/// Execute standard UVC VS_PROBE (SET_CUR -> GET_CUR) followed by VS_COMMIT (SET_CUR).
/// `xferFn` signature: (bRequest, wValue, wIndex, bufKva, len) -> status (0 = ok).
let negotiateProbeCommit
    (bcdUvc: int)
    (vsInterface: int)
    (req: UvcStreamControl)
    (ioBuf: KPtr)
    (xferFn: int -> int -> int -> KPtr -> int -> int)
    : UvcStreamControl option =
    let sz = encodeProbeCommit ioBuf bcdUvc req
    if sz <= 0 then None
    else
        let probeVal = UVC_VS_PROBE_CONTROL <<< 8
        let commitVal = UVC_VS_COMMIT_CONTROL <<< 8
        if xferFn UVC_REQ_SET_CUR probeVal vsInterface ioBuf sz <> 0 then None
        elif xferFn UVC_REQ_GET_CUR probeVal vsInterface ioBuf sz <> 0 then None
        else
            match decodeProbeCommit ioBuf bcdUvc sz with
            | None -> None
            | Some negotiated ->
                if negotiated.FormatIndex <> req.FormatIndex ||
                   negotiated.FrameIndex <> req.FrameIndex ||
                   negotiated.MaxVideoFrameSize <= 0 ||
                   negotiated.MaxPayloadTransferSize <= 2 then
                    None
                else
                    let _ = encodeProbeCommit ioBuf bcdUvc negotiated
                    if xferFn UVC_REQ_SET_CUR commitVal vsInterface ioBuf sz <> 0 then None
                    else Some negotiated

// ---- Zero-copy UVC payload header parser & direct-to-ring frame assembler --

type UvcPayloadHeader =
    { HeaderLen: int
      Flags: int
      Fid: int
      Eof: bool
      HasPts: bool
      HasScr: bool
      HasErr: bool
      Pts: int64
      ScrStc: int64
      ScrSof: int
      PayloadOffset: int
      PayloadLen: int }

let parsePayloadHeader (pkt: KPtr) (pktLen: int) : UvcPayloadHeader option =
    if kIsNull pkt || pktLen < 2 then None
    else
        let hLen = kRd8 pkt 0<bytes>
        let flags = kRd8 pkt 1<bytes>
        let hasPts = (flags &&& UVC_HDR_PTS) <> 0
        let hasScr = (flags &&& UVC_HDR_SCR) <> 0
        let minLen = 2 + (if hasPts then 4 else 0) + (if hasScr then 6 else 0)
        if hLen < minLen || hLen > pktLen then None
        else
            let mutable off = 2
            let pts =
                if hasPts then
                    let v = int64 (kRd32 pkt (off * 1<bytes>)) &&& 0xFFFFFFFFL
                    off <- off + 4
                    v
                else 0L
            let struct (scrStc, scrSof) =
                if hasScr then
                    let stc = int64 (kRd32 pkt (off * 1<bytes>)) &&& 0xFFFFFFFFL
                    let sof = kRd16 pkt ((off + 4) * 1<bytes>)
                    struct (stc, sof)
                else struct (0L, 0)
            Some
                { HeaderLen = hLen
                  Flags = flags
                  Fid = flags &&& UVC_HDR_FID
                  Eof = (flags &&& UVC_HDR_EOF) <> 0
                  HasPts = hasPts
                  HasScr = hasScr
                  HasErr = (flags &&& UVC_HDR_ERR) <> 0
                  Pts = pts
                  ScrStc = scrStc
                  ScrSof = scrSof
                  PayloadOffset = hLen
                  PayloadLen = pktLen - hLen }

type UvcRingTarget =
    { AcquireSlot: unit -> struct (int * KPtr * PAddr * int)
      CommitSlot: int -> int -> int64 -> int64 -> int64 -> bool }

type UvcZeroCopyAssembler =
    { Target: UvcRingTarget
      MaxFrameBytes: int
      mutable ActiveSlotIdx: int
      mutable ActiveSlotKva: KPtr
      mutable ActiveSlotPaddr: PAddr
      mutable ActiveSlotCap: int
      mutable CurrentFill: int
      mutable CurrentFid: int
      mutable CurrentPts: int64
      mutable CurrentScr: int64
      mutable Broken: bool
      mutable FrameEnded: bool
      mutable NextSeq: int64
      mutable CompletedFrames: int64
      mutable DroppedErrorFrames: int64
      mutable DroppedOverflowFrames: int64
      mutable IntermediateCopyCount: int64 }

let createZeroCopyAssembler (target: UvcRingTarget) (maxFrameBytes: int) : UvcZeroCopyAssembler =
    { Target = target
      MaxFrameBytes = maxFrameBytes
      ActiveSlotIdx = -1
      ActiveSlotKva = kptrNull
      ActiveSlotPaddr = paddrOf 0L
      ActiveSlotCap = 0
      CurrentFill = 0
      CurrentFid = -1
      CurrentPts = 0L
      CurrentScr = 0L
      Broken = false
      FrameEnded = false
      NextSeq = 1L
      CompletedFrames = 0L
      DroppedErrorFrames = 0L
      DroppedOverflowFrames = 0L
      IntermediateCopyCount = 0L }

let private resetFrameSlot (a: UvcZeroCopyAssembler) : unit =
    a.ActiveSlotIdx <- -1
    a.ActiveSlotKva <- kptrNull
    a.ActiveSlotPaddr <- paddrOf 0L
    a.ActiveSlotCap <- 0
    a.CurrentFill <- 0

let private finalizeCurrentFrame (a: UvcZeroCopyAssembler) : bool =
    let committed =
        if not a.Broken && a.ActiveSlotIdx >= 0 && a.CurrentFill > 0 then
            let ok = a.Target.CommitSlot a.ActiveSlotIdx a.CurrentFill a.NextSeq a.CurrentPts a.CurrentScr
            if ok then
                a.NextSeq <- a.NextSeq + 1L
                a.CompletedFrames <- a.CompletedFrames + 1L
            ok
        else false
    resetFrameSlot a
    a.FrameEnded <- true
    committed

/// Ingest one USB UVC isoch/bulk packet directly into the active shared Rbt.Pipe
/// ring slot (0 intermediate staging copies). Returns true if a frame completed.
let ingestPacket (a: UvcZeroCopyAssembler) (pkt: KPtr) (pktLen: int) : bool =
    match parsePayloadHeader pkt pktLen with
    | None ->
        if not a.Broken then
            a.Broken <- true
            a.DroppedErrorFrames <- a.DroppedErrorFrames + 1L
        false
    | Some hdr ->
        let mutable completed = false
        if hdr.Fid <> a.CurrentFid then
            if a.CurrentFid >= 0 && not a.FrameEnded then
                if finalizeCurrentFrame a then completed <- true
            a.CurrentFid <- hdr.Fid
            a.CurrentPts <- hdr.Pts
            a.CurrentScr <- hdr.ScrStc
            a.Broken <- false
            a.FrameEnded <- false
            resetFrameSlot a
        elif hdr.HasPts && a.CurrentPts = 0L then
            a.CurrentPts <- hdr.Pts
        if hdr.HasScr && a.CurrentScr = 0L then
            a.CurrentScr <- hdr.ScrStc

        if not a.FrameEnded then
            if hdr.HasErr then
                if not a.Broken then
                    a.Broken <- true
                    a.DroppedErrorFrames <- a.DroppedErrorFrames + 1L
                if a.ActiveSlotIdx >= 0 && a.CurrentFill > 0 then
                    kZero a.ActiveSlotKva (a.CurrentFill * 1<bytes>)
                resetFrameSlot a
            elif not a.Broken && hdr.PayloadLen > 0 then
                if a.ActiveSlotIdx < 0 then
                    let struct (idx, kva, paddr, cap) = a.Target.AcquireSlot ()
                    if idx < 0 || kIsNull kva || cap <= 0 then
                        a.Broken <- true
                        a.DroppedOverflowFrames <- a.DroppedOverflowFrames + 1L
                    else
                        a.ActiveSlotIdx <- idx
                        a.ActiveSlotKva <- kva
                        a.ActiveSlotPaddr <- paddr
                        a.ActiveSlotCap <- if a.MaxFrameBytes > 0 && a.MaxFrameBytes < cap then a.MaxFrameBytes else cap
                if not a.Broken && a.ActiveSlotIdx >= 0 then
                    if a.CurrentFill + hdr.PayloadLen > a.ActiveSlotCap then
                        a.Broken <- true
                        a.DroppedOverflowFrames <- a.DroppedOverflowFrames + 1L
                        kZero a.ActiveSlotKva (a.CurrentFill * 1<bytes>)
                        resetFrameSlot a
                    else
                        // Direct write from USB packet payload straight into shared Rbt.Pipe ring slot.
                        let dst = kAdd a.ActiveSlotKva (a.CurrentFill * 1<bytes>)
                        let src = kAdd pkt (hdr.PayloadOffset * 1<bytes>)
                        kCopy dst src (hdr.PayloadLen * 1<bytes>)
                        a.CurrentFill <- a.CurrentFill + hdr.PayloadLen
            if hdr.Eof then
                if finalizeCurrentFrame a then completed <- true
        completed

