/// DisplayPort 1.2 Multi-Stream Transport: an MST branch device (a USB-C /
/// Thunderbolt dock or an MST hub) on the external DP port, with up to 15
/// downstream DP ports, each with an SST monitor or nothing plugged in.
///
///   --ext-sink mst:2560x1440+1920x1080+-     three ports, the third empty
///
/// Branch (DPCD of the upstream port): MSTM_CAP, a downstream-port block
/// with HPD, SINK_COUNT = monitors connected, GUID, and the sideband message
/// channel (DP 1.2 section 2.11): DOWN_REQ 0x1000 (source writes request
/// chunks), DOWN_REP 0x1400 (replies, DEVICE_SERVICE_IRQ_VECTOR_ESI0
/// DOWN_REP_MSG_RDY + IRQ_HPD), UP_REQ 0x1600 (CONNECTION_STATUS_NOTIFY on a
/// downstream plug/unplug, UP_REQ_MSG_RDY), UP_REP 0x1200.  Chunks carry the
/// 4-bit header CRC and 8-bit body CRC drm checks; replies longer than one
/// 48-byte chunk go out one chunk per DOWN_REP_MSG_RDY.  Requests handled:
/// LINK_ADDRESS, ENUM_PATH_RESOURCES, ALLOCATE_PAYLOAD, QUERY_PAYLOAD,
/// CLEAR_PAYLOAD_ID_TABLE, REMOTE_DPCD_READ/WRITE, REMOTE_I2C_READ/WRITE
/// (EDID of the monitor on that port), POWER_UP/DOWN_PHY; others are NAKed.
///
/// Payload: the VC payload ID table (DPCD 0x1C0-0x1C2 -> 0x2C0 status,
/// 0x2C1.. slots), ACT_HANDLED once the source sends ACT.  Source side
/// (TGL+): TRANS_DDI_FUNC_CTL DP_MST mode, MST_TRANSPORT_SELECT (the primary
/// transcoder whose DP_TP_CTL runs the link), VC_PAYLOAD_ALLOC toggles send
/// ACT -> DP_TP_STATUS ACT_SENT (W1C); the stream's time slots are the
/// TU size in TRANS_DATA_M1.
///
/// Each frame the branch judges every stream: the source's slots must match
/// a VC payload allocated to a connected port, the bandwidth must fit, and
/// the mode must be one the monitor on that port offers.  Held for three
/// frames, a problem is HWLINT dp_mst_stream (that monitor shows nothing).
module FakeGpu.Mst

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open FakeGpu.Regs

let DOWN_REQ = 0x1000
let UP_REP = 0x1200
let DOWN_REP = 0x1400
let UP_REQ = 0x1600
let private DOWN_REP_MSG_RDY = 0x10uy
let private UP_REQ_MSG_RDY = 0x20uy
let private ACT_SENT = 1u <<< 24
let private VC_PAYLOAD_ALLOC = 1u <<< 8
let private CHUNK = 48

// ------------------------------------------------------------ CRCs ----

/// drm_dp_msg_header_crc4 (polynomial x^4 + x + 1).
let crc4 (data: byte[]) (nibbles: int) =
    let mutable rem = 0
    for bit in 0 .. nibbles * 4 - 1 do
        rem <- (rem <<< 1) ||| ((int data.[bit / 8] >>> (7 - bit % 8)) &&& 1)
        if rem &&& 0x10 <> 0 then rem <- rem ^^^ 0x13
    for _ in 1 .. 4 do
        rem <- rem <<< 1
        if rem &&& 0x10 <> 0 then rem <- rem ^^^ 0x13
    byte (rem &&& 0xF)

/// drm_dp_msg_data_crc4 (an 8-bit CRC, polynomial 0xD5).
let crc8 (data: byte[]) (off: int) (n: int) =
    let mutable rem = 0
    for bit in 0 .. n * 8 - 1 do
        rem <- (rem <<< 1) ||| ((int data.[off + bit / 8] >>> (7 - bit % 8)) &&& 1)
        if rem &&& 0x100 <> 0 then rem <- rem ^^^ 0xD5
    for _ in 1 .. 8 do
        rem <- rem <<< 1
        if rem &&& 0x100 <> 0 then rem <- rem ^^^ 0xD5
    byte (rem &&& 0xFF)

/// One sideband chunk: header (LCT 1, no RAD) + body + body CRC.
let chunk (broadcast: bool) (pathMsg: bool) (somt: bool) (eomt: bool) (seqno: int) (body: byte[]) =
    let h = [| 0x10uy                                                          // LCT 1, LCR 0
               (if broadcast then 0x80uy else 0uy) ||| (if pathMsg then 0x40uy else 0uy) ||| byte ((body.Length + 1) &&& 0x3F)
               (if somt then 0x80uy else 0uy) ||| (if eomt then 0x40uy else 0uy) ||| byte ((seqno &&& 1) <<< 4) |]
    h.[2] <- h.[2] ||| crc4 h 5
    Array.concat [ h; body; [| crc8 body 0 body.Length |] ]

/// A whole message as chunks of at most 48 bytes (3 header + 44 body + CRC).
let chunks (broadcast: bool) (pathMsg: bool) (seqno: int) (msg: byte[]) =
    let space = CHUNK - 3 - 1
    let n = max 1 ((msg.Length + space - 1) / space)
    [ for i in 0 .. n - 1 ->
        let part = msg.[i * space .. min msg.Length ((i + 1) * space) - 1]
        chunk broadcast pathMsg (i = 0) (i = n - 1) seqno part ]

// ------------------------------------------------------------ state ----

/// A downstream port of the branch: an SST monitor or nothing.
type Port(num: int, spec: Edid.SinkSpec option) =
    member _.Num = num
    member val Spec = spec with get, set
    /// The monitor last seen on the port (mst-plug without a mode puts it back).
    member val Last = spec with get, set
    member this.Connected = this.Spec.IsSome
    member val Dpcd : byte[] = Array.zeroCreate 0x800
    member val Segment = 0 with get, set
    member val Offset = 0 with get, set
    member val PhyUp = true with get, set

type Branch(name: string, ports: Port[]) =
    member _.Name = name
    member _.Ports = ports
    member val ReqBuf : byte[] = Array.zeroCreate 512
    member val ReqLen = 0 with get, set
    member val ReqMsg = ResizeArray<byte>()
    member val RepQueue = Queue<byte[]>()
    member val RepCur : byte[] = [||] with get, set
    member val UpQueue = Queue<byte[]>()
    member val UpCur : byte[] = [||] with get, set
    member val UpSeq = 0 with get, set
    /// ALLOCATE_PAYLOAD: VCPI -> (port, PBN).
    member val Allocs = Dictionary<int, int * int>()
    /// VC payload ID table: time slot (1..63) -> VCPI.
    member val Slots : byte[] = Array.zeroCreate 64
    member val TableStatus = 0uy with get, set
    /// Transcoders streaming (VC_PAYLOAD_ALLOC set), in the order they started.
    member val Streams = ResizeArray<int>()
    member val Bad = Dictionary<int, int>()
    member val LastState = Dictionary<int, string>()

let Guid = [| 0x46uy; 0x53uy; 0x43uy; 0x2Duy; 0x4Duy; 0x53uy; 0x54uy; 0x2Duy
              0x48uy; 0x55uy; 0x42uy; 0x00uy; 0x12uy; 0x34uy; 0x56uy; 0x78uy |]

let isMst (k: DpSink) = k.Spec.Kind = "mst"

let private branches = ConditionalWeakTable<DpSink, Branch>()

let private build (k: DpSink) =
    let ports =
        k.Spec.Name.Split('+')
        |> Array.mapi (fun i m ->
            let m = m.Trim()
            Port(i + 1, (if m = "-" || m = "" then None else Some(Edid.external ("dp:" + m)))))
    Branch(k.Spec.Name, ports)

/// The branch behind an MST sink (rebuilt when the dock is swapped).
let branchOf (k: DpSink) =
    match branches.TryGetValue k with
    | true, b when b.Name = k.Spec.Name -> b
    | _ ->
        let b = build k
        branches.AddOrUpdate(k, b)
        b

let private log (g: Gpu) (msg: string) = g.Log("[vfio-fakegpu] i915 mst: " + msg)

let connectedCount (b: Branch) = b.Ports |> Array.filter (fun p -> p.Connected) |> Array.length

/// Link bandwidth in PBN (54/64 MBps units) of the upstream link: trained
/// rate/lanes, else the receiver's maximum (8b/10b: rate * lanes * 32).
let private linkPbn (k: DpSink) =
    let rate = if k.Dpcd.[0x100] <> 0uy then int k.Dpcd.[0x100] else int (Link.maxRate k)
    let lanes = match int (k.Dpcd.[0x101] &&& 0x1Fuy) with 0 -> Link.maxLanes k | n -> n
    rate * lanes * 32

let private allocated (b: Branch) (exceptVcpi: int) =
    b.Allocs |> Seq.sumBy (fun kv -> if kv.Key = exceptVcpi then 0 else snd kv.Value)

// ------------------------------------------------ downstream monitors ----

/// DPCD of the SST monitor on a port (DP 1.2, HBR2 x4).
let private portDpcd (p: Port) (a: int) =
    match a with
    | 0x000 -> 0x12uy
    | 0x001 -> 0x14uy
    | 0x002 -> 0x84uy
    | 0x003 -> 0x01uy
    | 0x200 -> 0x01uy
    | 0x600 -> if p.Dpcd.[0x600] = 0uy then 1uy else p.Dpcd.[0x600]
    | a when a < p.Dpcd.Length && ((a >= 0x100 && a <= 0x1FF) || a = 0x600) -> p.Dpcd.[a]
    | _ -> 0uy

let private i2cWrite (p: Port) (dev: int) (bytes: byte[]) =
    if dev = 0x30 && bytes.Length > 0 then p.Segment <- int bytes.[0]
    elif dev = 0x50 && bytes.Length > 0 then p.Offset <- int bytes.[bytes.Length - 1]

let private i2cRead (p: Port) (dev: int) (n: int) =
    match p.Spec with
    | Some s when dev = 0x50 ->
        let e = s.Edid
        let start = p.Segment * 256 + p.Offset
        let data = Array.init n (fun i -> e.[(start + i) % e.Length])
        p.Offset <- (p.Offset + n) &&& 0xFF
        Some data
    | _ -> None

// ------------------------------------------------------------ requests ----

let private nak (reqType: int) (reason: byte) =
    Array.concat [ [| 0x80uy ||| byte reqType |]; Guid; [| reason; 0uy |] ]

let private NAK_BAD_PARAM = 4uy
let private NAK_ALLOCATE_FAIL = 10uy
let private NAK_I2C_NAK = 9uy

let private portOf (b: Branch) (n: int) = b.Ports |> Array.tryFind (fun p -> p.Num = n)

let private linkAddress (b: Branch) =
    let out = ResizeArray<byte>()
    out.Add 0x01uy
    out.AddRange Guid
    out.Add(byte (b.Ports.Length + 1))
    // input port 0: upstream, a source; message capable, DP plug status
    out.Add(0x80uy ||| (1uy <<< 4))
    out.Add 0xC0uy
    for p in b.Ports do
        let peer = if p.Connected then 3uy else 0uy                    // SST sink / none
        out.Add((peer <<< 4) ||| byte (p.Num &&& 0xF))
        out.Add(if p.Connected then 0x40uy else 0uy)                    // ddps
        out.Add(if p.Connected then 0x12uy else 0uy)                    // dpcd revision
        out.AddRange(Array.zeroCreate<byte> 16)                         // peer GUID (SST sink: none)
        out.Add(if p.Connected then 0x11uy else 0uy)                    // 1 SDP stream, 1 sink
    out.ToArray()

let private handle (g: Gpu) (k: DpSink) (b: Branch) (lct: int) (msg: byte[]) : byte[] =
    let t = int msg.[0] &&& 0x7F
    let arg i = if i < msg.Length then int msg.[i] else 0
    let port () = portOf b (arg 1 >>> 4)
    if lct <> 1 then nak t NAK_BAD_PARAM
    else
    match t with
    | 0x01 -> linkAddress b
    | 0x10 ->                                                           // ENUM_PATH_RESOURCES
        match port () with
        | Some p ->
            let full = if p.Connected then min (linkPbn k) (0x14 * 4 * 32) else 0
            let avail = max 0 (full - allocated b -1)
            [| 0x10uy; byte (p.Num <<< 4); byte (full >>> 8); byte full; byte (avail >>> 8); byte avail |]
        | None -> nak t NAK_BAD_PARAM
    | 0x11 ->                                                           // ALLOCATE_PAYLOAD
        let vcpi = arg 2 &&& 0x7F
        let pbn = (arg 3 <<< 8) ||| arg 4
        match port () with
        | Some p when pbn = 0 ->
            b.Allocs.Remove vcpi |> ignore
            [| 0x11uy; byte (p.Num <<< 4); byte vcpi; 0uy; 0uy |]
        | Some p when p.Connected && vcpi >= 1 && pbn <= linkPbn k - allocated b vcpi ->
            b.Allocs.[vcpi] <- (p.Num, pbn)
            [| 0x11uy; byte (p.Num <<< 4); byte vcpi; byte (pbn >>> 8); byte pbn |]
        | Some p when p.Connected ->
            log g $"ALLOCATE_PAYLOAD port {p.Num} vcpi {vcpi} pbn {pbn} refused: link has {linkPbn k - allocated b vcpi} PBN left"
            nak t NAK_ALLOCATE_FAIL
        | _ -> nak t NAK_BAD_PARAM
    | 0x12 ->                                                           // QUERY_PAYLOAD
        let vcpi = arg 2 &&& 0x7F
        match port (), b.Allocs.TryGetValue vcpi with
        | Some p, (true, (_, pbn)) -> [| 0x12uy; byte (p.Num <<< 4); byte (pbn >>> 8); byte pbn |]
        | Some p, _ -> [| 0x12uy; byte (p.Num <<< 4); 0uy; 0uy |]
        | _ -> nak t NAK_BAD_PARAM
    | 0x14 ->                                                           // CLEAR_PAYLOAD_ID_TABLE
        b.Allocs.Clear()
        [| 0x14uy |]
    | 0x20 ->                                                           // REMOTE_DPCD_READ
        match port () with
        | Some p when p.Connected ->
            let a = ((arg 1 &&& 0xF) <<< 16) ||| (arg 2 <<< 8) ||| arg 3
            let n = arg 4
            Array.append [| 0x20uy; byte p.Num; byte n |] (Array.init n (fun i -> portDpcd p (a + i)))
        | _ -> nak t NAK_BAD_PARAM
    | 0x21 ->                                                           // REMOTE_DPCD_WRITE
        match port () with
        | Some p when p.Connected ->
            let a = ((arg 1 &&& 0xF) <<< 16) ||| (arg 2 <<< 8) ||| arg 3
            let n = arg 4
            for i in 0 .. n - 1 do
                let x = a + i
                if x < p.Dpcd.Length && 5 + i < msg.Length then p.Dpcd.[x] <- msg.[5 + i]
            [| 0x21uy; byte p.Num |]
        | _ -> nak t NAK_BAD_PARAM
    | 0x22 ->                                                           // REMOTE_I2C_READ
        match port () with
        | Some p when p.Connected ->
            let ntx = arg 1 &&& 3
            let mutable i = 2
            for _ in 1 .. ntx do
                let dev = arg i &&& 0x7F
                let n = arg (i + 1)
                let bytes = if i + 2 + n <= msg.Length then msg.[i + 2 .. i + 1 + n] else [||]
                i2cWrite p dev bytes
                i <- i + 2 + n + 1
            let dev = arg i &&& 0x7F
            let n = arg (i + 1)
            match i2cRead p dev n with
            | Some data -> Array.append [| 0x22uy; byte p.Num; byte n |] data
            | None -> nak t NAK_I2C_NAK
        | _ -> nak t NAK_BAD_PARAM
    | 0x23 ->                                                           // REMOTE_I2C_WRITE
        match port () with
        | Some p when p.Connected ->
            let dev = arg 2 &&& 0x7F
            let n = arg 3
            if dev = 0x30 || dev = 0x50 then
                i2cWrite p dev (if 4 + n <= msg.Length then msg.[4 .. 3 + n] else [||])
                [| 0x23uy; byte p.Num |]
            else nak t NAK_I2C_NAK
        | _ -> nak t NAK_BAD_PARAM
    | 0x24 | 0x25 ->                                                    // POWER_UP_PHY / POWER_DOWN_PHY
        match port () with
        | Some p ->
            p.PhyUp <- (t = 0x24)
            [| byte t; byte (p.Num <<< 4) |]
        | None -> nak t NAK_BAD_PARAM
    | _ -> nak t NAK_BAD_PARAM

/// Put the next queued reply chunk in DOWN_REP, if the last one was taken.
let private presentReply (g: Gpu) (k: DpSink) (b: Branch) =
    if k.Link.DevIrq &&& DOWN_REP_MSG_RDY = 0uy && b.RepQueue.Count > 0 then
        b.RepCur <- b.RepQueue.Dequeue()
        k.Link.DevIrq <- k.Link.DevIrq ||| DOWN_REP_MSG_RDY
        Hpd.irqHpd g k

let private presentUp (g: Gpu) (k: DpSink) (b: Branch) =
    if k.Link.DevIrq &&& UP_REQ_MSG_RDY = 0uy && b.UpQueue.Count > 0 then
        b.UpCur <- b.UpQueue.Dequeue()
        k.Link.DevIrq <- k.Link.DevIrq ||| UP_REQ_MSG_RDY
        Hpd.irqHpd g k

/// The source wrote DEVICE_SERVICE_IRQ_VECTOR(_ESI0) (W1C already applied).
let onIrqAck (g: Gpu) (k: DpSink) =
    if isMst k then
        let b = branchOf k
        presentReply g k b
        presentUp g k b

let private reqName t =
    match t with
    | 0x01 -> "LINK_ADDRESS" | 0x10 -> "ENUM_PATH_RESOURCES" | 0x11 -> "ALLOCATE_PAYLOAD"
    | 0x12 -> "QUERY_PAYLOAD" | 0x14 -> "CLEAR_PAYLOAD_ID_TABLE" | 0x20 -> "REMOTE_DPCD_READ"
    | 0x21 -> "REMOTE_DPCD_WRITE" | 0x22 -> "REMOTE_I2C_READ" | 0x23 -> "REMOTE_I2C_WRITE"
    | 0x24 -> "POWER_UP_PHY" | 0x25 -> "POWER_DOWN_PHY" | 0x38 -> "QUERY_STREAM_ENC_STATUS"
    | t -> "0x" + t.ToString("x2")

/// A complete chunk sits in ReqBuf[0 .. len-1]: check, collect, answer.
let private takeChunk (g: Gpu) (k: DpSink) (b: Branch) =
    let buf = b.ReqBuf
    if b.ReqLen >= 3 && buf.[0] <> 0uy then
        let lct = int buf.[0] >>> 4
        let hl = 3 + lct / 2
        if b.ReqLen >= hl then
            let msgLen = int buf.[hl - 2] &&& 0x3F
            if b.ReqLen >= hl + msgLen then
                b.ReqLen <- 0
                if crc4 buf (hl * 2 - 1) <> (buf.[hl - 1] &&& 0xFuy) then
                    log g "sideband request header CRC mismatch: ignored"
                elif msgLen < 1 || crc8 buf hl (msgLen - 1) <> buf.[hl + msgLen - 1] then
                    log g "sideband request body CRC mismatch: ignored"
                else
                    let somt = buf.[hl - 1] &&& 0x80uy <> 0uy
                    let eomt = buf.[hl - 1] &&& 0x40uy <> 0uy
                    let seqno = (int buf.[hl - 1] >>> 4) &&& 1
                    let pathMsg = buf.[hl - 2] &&& 0x40uy <> 0uy
                    if somt then b.ReqMsg.Clear()
                    b.ReqMsg.AddRange(buf.[hl .. hl + msgLen - 2])
                    if eomt && b.ReqMsg.Count > 0 then
                        let msg = b.ReqMsg.ToArray()
                        b.ReqMsg.Clear()
                        let rep = handle g k b lct msg
                        let t = int msg.[0] &&& 0x7F
                        let hex = msg |> Array.map (fun x -> x.ToString("x2")) |> String.concat " "
                        if rep.[0] &&& 0x80uy <> 0uy then log g $"{reqName t} -> NAK reason {rep.[17]} (request {hex})"
                        elif g.Opts.HwLint then
                            log g $"{reqName t} seq {seqno} -> ack {rep.Length} bytes (queued {b.RepQueue.Count} chunks, rdy={k.Link.DevIrq &&& DOWN_REP_MSG_RDY <> 0uy})"
                        for c in chunks false pathMsg seqno rep do b.RepQueue.Enqueue c
                        presentReply g k b

let isSideband (a: int) = a >= DOWN_REQ && a < 0x1800

/// Source writes into the sideband area (DOWN_REQ chunks, UP_REP replies).
let sidebandWrite (g: Gpu) (k: DpSink) (address: int) (payload: byte[]) =
    if isMst k then
        let b = branchOf k
        if address >= DOWN_REQ && address < UP_REP then
            let off = address - DOWN_REQ
            if off = 0 then b.ReqLen <- 0
            for i in 0 .. payload.Length - 1 do
                if off + i < b.ReqBuf.Length then b.ReqBuf.[off + i] <- payload.[i]
            b.ReqLen <- max b.ReqLen (off + payload.Length)
            takeChunk g k b

let sidebandRead (k: DpSink) (a: int) =
    if not (isMst k) then 0uy
    else
        let b = branchOf k
        let at (buf: byte[]) i = if i < buf.Length then buf.[i] else 0uy
        if a >= DOWN_REP && a < UP_REQ then at b.RepCur (a - DOWN_REP)
        elif a >= UP_REQ && a < 0x1800 then at b.UpCur (a - UP_REQ)
        else 0uy

// ------------------------------------------------------------ DPCD ----

/// Branch DPCD bytes that differ from a plain SST receiver (None: not ours).
let dpcdRead (k: DpSink) (a: int) : byte option =
    if not (isMst k) then None
    else
        let b = branchOf k
        match a with
        | 0x005 -> Some 0x01uy                                        // DFP present, DP
        | 0x007 -> Some(byte (min 15 b.Ports.Length))                  // DFP count
        | a when a >= 0x080 && a < 0x080 + min 4 b.Ports.Length -> Some 0x08uy   // DP, HPD aware
        | 0x021 -> Some 0x01uy                                        // MSTM_CAP: MST
        | a when a >= 0x030 && a < 0x040 -> Some Guid.[a - 0x030]
        | 0x200 | 0x2002 -> Some(byte (connectedCount b))              // SINK_COUNT (_ESI)
        | 0x2C0 -> Some b.TableStatus
        | a when a > 0x2C0 && a < 0x300 -> Some b.Slots.[a - 0x2C0]
        | _ -> None

/// DPCD writes the branch reacts to (after the DPCD shadow was updated).
let dpcdWrite (g: Gpu) (k: DpSink) (address: int) (payload: byte[]) =
    if isMst k then
        let b = branchOf k
        let last = address + payload.Length - 1
        if g.Opts.HwLint && address <= 0x111 && last >= 0x111 then
            log g $"MSTM_CTRL <- 0x{payload.[0x111 - address]:x2} (pending rep {b.RepQueue.Count} chunks, up {b.UpQueue.Count})"
        if address <= 0x2C0 && last >= 0x2C0 then
            let v = payload.[0x2C0 - address]
            if v &&& 1uy <> 0uy then b.TableStatus <- 0uy             // UPDATED (+ ACT_HANDLED) W1C
        if address <= 0x1C2 && last >= 0x1C2 then
            let vcpi = int k.Dpcd.[0x1C0] &&& 0x3F
            let start = int k.Dpcd.[0x1C1] &&& 0x3F
            let count = int k.Dpcd.[0x1C2] &&& 0x3F
            if vcpi = 0 && start = 0 && count = 0x3F then Array.fill b.Slots 0 64 0uy
            else
                for i in 1 .. 63 do if int b.Slots.[i] = vcpi then b.Slots.[i] <- 0uy
                if count > 0 then
                    for i in start .. min 63 (start + count - 1) do
                        if b.Slots.[i] <> 0uy && g.Opts.HwLint then
                            Lint.report g "dp_mst_payload_overlap" 0x1C0
                                $"VC payload {vcpi} slots {start}+{count} overlap VCPI {b.Slots.[i]} at slot {i}"
                        if i >= 1 then b.Slots.[i] <- byte vcpi
            b.TableStatus <- 1uy                                       // PAYLOAD_TABLE_UPDATED

/// Reset on cable out: the dock loses its MST state.
let reset (k: DpSink) =
    match branches.TryGetValue k with
    | true, b ->
        b.Allocs.Clear(); Array.fill b.Slots 0 64 0uy; b.TableStatus <- 0uy
        b.RepQueue.Clear(); b.RepCur <- [||]; b.UpQueue.Clear(); b.UpCur <- [||]
        b.ReqLen <- 0; b.ReqMsg.Clear(); b.Streams.Clear()
        for p in b.Ports do p.PhyUp <- true; Array.fill p.Dpcd 0 p.Dpcd.Length 0uy
    | _ -> ()

// ------------------------------------------------ downstream hotplug ----

/// CONNECTION_STATUS_NOTIFY up request for port p (broadcast).
let private notify (g: Gpu) (k: DpSink) (b: Branch) (p: Port) =
    if k.Dpcd.[0x111] &&& 0x03uy = 0x03uy then                         // MST_EN + UP_REQ_EN
        let st = (if p.Connected then 0x20uy ||| 3uy else 0uy)
        let body = Array.concat [ [| 0x02uy; byte (p.Num <<< 4) |]; Guid; [| st |] ]
        for c in chunks true false b.UpSeq body do b.UpQueue.Enqueue c
        b.UpSeq <- b.UpSeq ^^^ 1
        presentUp g k b
    else Hpd.irqHpd g k

/// Control: monitor on downstream port n unplugged / plugged.
let setPort (g: Gpu) (k: DpSink) (n: int) (spec: Edid.SinkSpec option) =
    let b = branchOf k
    match portOf b n with
    | None -> failwith $"the dock has ports 1..{b.Ports.Length}"
    | Some p ->
        let wasOn = p.Connected
        p.Spec <- spec
        (match spec with Some s -> p.Last <- Some s | None -> ())
        p.Segment <- 0; p.Offset <- 0
        Array.fill p.Dpcd 0 p.Dpcd.Length 0uy
        if wasOn <> p.Connected || spec.IsSome then
            log g ($"port {n} " + (match spec with Some s -> "plugged " + s.Name | None -> "unplugged"))
            if k.Connected then notify g k b p
        p

// ------------------------------------------------------------ source ----

let isFuncCtl (reg: int) = reg >= 0x60400 && reg <= 0x63400 && (reg &&& 0xFFF) = 0x400
let isDpTpStatus (reg: int) = reg >= 0x60544 && reg <= 0x63544 && (reg &&& 0xFFF) = 0x544

/// DP_TP_STATUS: ACT_SENT is write-1-to-clear, the rest is status.
let dpTpStatusWrite (g: Gpu) (reg: int) (v: uint32) =
    g.Put(reg, g.U32 reg &&& ~~~(v &&& ACT_SENT))

let private funcMst (v: uint32) = v &&& (1u <<< 31) <> 0u && (v >>> 24) &&& 7u = 3u

/// TRANS_DDI_FUNC_CTL write: a VC_PAYLOAD_ALLOC change on an MST transcoder
/// sends ACT on the primary transcoder's link.
let funcCtlWrite (g: Gpu) (reg: int) (old: uint32) (v: uint32) =
    g.Put(reg, v)
    let t = (reg - 0x60400) / 0x1000
    let mst = funcMst v || funcMst old
    if mst && (old ^^^ v) &&& VC_PAYLOAD_ALLOC <> 0u then
        let primary = int ((v >>> 10) &&& 3u)
        let tp = g.U32(0x60540 + 0x1000 * primary)
        let linkUp = tp &&& (1u <<< 31) <> 0u && tp &&& (1u <<< 27) <> 0u
        match g.Ext with
        | Some k when isMst k && (v >>> 27) &&& 0xFu = g.ExtDdiSelect ->
            let b = branchOf k
            if v &&& VC_PAYLOAD_ALLOC <> 0u then (if not (b.Streams.Contains t) then b.Streams.Add t)
            else b.Streams.Remove t |> ignore
            if linkUp then
                let st = 0x60544 + 0x1000 * primary
                g.Put(st, g.U32 st ||| ACT_SENT)
                if k.Connected && k.Trained then b.TableStatus <- b.TableStatus ||| 2uy     // ACT_HANDLED
        | _ -> ()

// ------------------------------------------------------------ judge ----

/// Per frame: every MST stream must land on a connected monitor that can
/// show it (see the module comment).
let onVblank (g: Gpu) (pipe: int) =
    match g.Ext with
    | Some k when isMst k && k.Connected ->
        let b = branchOf k
        let func = g.U32(I915_TRANS_DDI_FUNC_CTL pipe)
        if funcMst func && (func >>> 27) &&& 0xFu = g.ExtDdiSelect && func &&& VC_PAYLOAD_ALLOC <> 0u
           && b.Streams.Contains pipe then
            let tu = int ((g.U32(0x60030 + 0x1000 * pipe) >>> 25) &&& 0x3Fu) + 1
            // allocations in slot order <-> streams in start order
            let allocs =
                [ for vcpi in (b.Slots.[1..] |> Array.distinct |> Array.filter (fun v -> v <> 0uy)) ->
                    let v = int vcpi
                    v, Array.IndexOf(b.Slots, vcpi), (b.Slots |> Array.filter (fun s -> s = vcpi)).Length ]
                |> List.sortBy (fun (_, start, _) -> start)
            let idx = b.Streams.IndexOf pipe
            let primary = int ((func >>> 10) &&& 3u)
            let tp = g.U32(0x60540 + 0x1000 * primary)
            let ht = int (g.U32(I915_TRANS_HTOTAL pipe) &&& 0xFFFFu) + 1
            let vt = int (g.U32(I915_TRANS_VTOTAL pipe) &&& 0xFFFFu) + 1
            let htot = int ((g.U32(I915_TRANS_HTOTAL pipe) >>> 16) &&& 0xFFFFu) + 1
            let vtot = int ((g.U32(I915_TRANS_VTOTAL pipe) >>> 16) &&& 0xFFFFu) + 1
            let bpp = 3 * (match (func >>> 20) &&& 7u with 1u -> 10 | 2u -> 6 | 3u -> 12 | _ -> 8)
            let rate = int k.Dpcd.[0x100]
            let lanes = int (k.Dpcd.[0x101] &&& 0x1Fuy)
            let target =
                match List.tryItem idx allocs with
                | Some(vcpi, start, count) ->
                    match b.Allocs.TryGetValue vcpi with
                    | true, (port, pbn) -> Some(vcpi, start, count, portOf b port, pbn)
                    | _ -> Some(vcpi, start, count, None, 0)
                | None -> None
            let problems =
                [ if tp &&& (1u <<< 31) = 0u || tp &&& (1u <<< 27) = 0u then yield $"primary transcoder {primary} DP_TP_CTL not enabled in MST mode"
                  if k.Dpcd.[0x111] &&& 1uy = 0uy then yield "branch not in MST mode (MSTM_CTRL)"
                  if not k.Trained then yield "upstream link not trained"
                  match target with
                  | None -> yield $"no VC payload in the branch's table for stream {idx} ({tu} slots)"
                  | Some(vcpi, start, count, port, pbn) ->
                      if count <> tu then yield $"VCPI {vcpi} has {count} slots at {start}, the source sends {tu}"
                      match port with
                      | None -> yield $"VCPI {vcpi} not allocated to a port (ALLOCATE_PAYLOAD)"
                      | Some p when not p.Connected -> ()      // monitor pulled while streaming: nothing to show, not a source error
                      | Some p ->
                          let s = p.Spec.Value
                          // the EDID's modes, plus 640x480@60, which every DP sink must take (DP 1.2 5.2.1.2)
                          let modes = s.Modes @ [ List.head Edid.dmtEstablished ]
                          if not (modes |> List.exists (fun m -> m.HActive = ht && m.VActive = vt && m.HTotal = htot && m.VTotal = vtot)) then
                              yield $"port {p.Num} monitor ({s.Name}) has no {ht}x{vt} mode with totals {htot}x{vtot}"
                          if rate > 0 && lanes > 0 then
                              match Timing.pixelClockKHz g pipe with
                              | Some khz ->
                                  let need = khz * float bpp / 8.0 / (float rate * 27000.0 * float lanes / 64.0)
                                  if float tu + 0.001 < need then yield $"stream needs {need:F2} slots, has {tu}"
                              | None -> ()
                              let pbnDiv = rate * lanes / 2
                              if pbn > count * pbnDiv then yield $"VCPI {vcpi} PBN {pbn} exceeds its {count} slots ({count * pbnDiv} PBN)" ]
            let ok = problems.IsEmpty
            let state =
                match target with
                | Some(vcpi, start, count, Some p, _) when ok -> $"port {p.Num}: picture {ht}x{vt} from pipe {pipe} (VCPI {vcpi}, slots {start}+{count})"
                | _ -> $"pipe {pipe}: " + String.concat "; " problems
            let n = if ok then 0 else (match b.Bad.TryGetValue pipe with | true, n -> n + 1 | _ -> 1)
            b.Bad.[pipe] <- n
            if n = 0 || n >= 3 then
                match b.LastState.TryGetValue pipe with
                | true, s when s = state -> ()
                | _ ->
                    b.LastState.[pipe] <- state
                    log g (if ok then state else "no picture: " + state)
                    if not ok then Lint.report g "dp_mst_stream" (I915_TRANS_DDI_FUNC_CTL pipe) ("MST stream shows no picture: " + state)
        elif not (b.Streams.Contains pipe) then b.LastState.Remove pipe |> ignore
    | _ -> ()
