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

/// RAD bytes for a path of output ports (first hop in the high nibble).
let radBytes (path: int list) =
    let a = Array.zeroCreate<byte> ((List.length path + 1) / 2)
    path |> List.iteri (fun i n -> a.[i / 2] <- a.[i / 2] ||| byte ((n &&& 0xF) <<< (if i % 2 = 0 then 4 else 0)))
    a

/// One sideband chunk at LCT = path length + 1 (the RAD names the branch
/// the message is to/from): header + body + body CRC.
let chunkAt (path: int list) (broadcast: bool) (pathMsg: bool) (somt: bool) (eomt: bool) (seqno: int) (body: byte[]) =
    let lct = List.length path + 1
    let h = Array.concat [ [| byte ((lct <<< 4) ||| (lct - 1)) |]          // LCT, LCR
                           radBytes path
                           [| (if broadcast then 0x80uy else 0uy) ||| (if pathMsg then 0x40uy else 0uy) ||| byte ((body.Length + 1) &&& 0x3F)
                              (if somt then 0x80uy else 0uy) ||| (if eomt then 0x40uy else 0uy) ||| byte ((seqno &&& 1) <<< 4) |] ]
    h.[h.Length - 1] <- h.[h.Length - 1] ||| crc4 h (h.Length * 2 - 1)
    Array.concat [ h; body; [| crc8 body 0 body.Length |] ]

/// One sideband chunk to/from the first branch (LCT 1, no RAD).
let chunk broadcast pathMsg somt eomt seqno body = chunkAt [] broadcast pathMsg somt eomt seqno body

/// A whole message as chunks of at most 48 bytes (header + body + CRC).
let chunksAt (path: int list) (broadcast: bool) (pathMsg: bool) (seqno: int) (msg: byte[]) =
    let space = CHUNK - (3 + List.length path / 2 + (if List.length path % 2 = 1 then 1 else 0)) - 1
    let n = max 1 ((msg.Length + space - 1) / space)
    [ for i in 0 .. n - 1 ->
        let part = msg.[i * space .. min msg.Length ((i + 1) * space) - 1]
        chunkAt path broadcast pathMsg (i = 0) (i = n - 1) seqno part ]

let chunks broadcast pathMsg seqno msg = chunksAt [] broadcast pathMsg seqno msg

// ------------------------------------------------------------ state ----

/// A downstream port of a branch: an SST monitor, another MST branch (a hub
/// daisy-chained behind it), or nothing.
type Port(num: int, spec: Edid.SinkSpec option) =
    member _.Num = num
    member val Spec = spec with get, set
    /// The monitor last seen on the port (mst-plug without a mode puts it back).
    member val Last = spec with get, set
    /// The branch plugged into this port, if a hub is.
    member val Child : Branch option = None with get, set
    member val LastChild : string option = None with get, set
    member this.Connected = this.Spec.IsSome || this.Child.IsSome
    member val Dpcd : byte[] = Array.zeroCreate 0x800
    member val Segment = 0 with get, set
    member val Offset = 0 with get, set
    member val PhyUp = true with get, set

/// A branch device: the dock on the source's port (Path = []) or a hub
/// behind one of its ports (Path = output ports from the dock down, the
/// RAD the source addresses it with).
and Branch(name: string, ports: Port[], path: int list, guid: byte[]) =
    member _.Name = name
    member _.Ports = ports
    member _.Path = path
    member _.Guid = guid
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

/// The branch's GUID: the dock's, or for a hub one derived from its path.
let guidOf (path: int list) =
    let g = Array.copy Guid
    if not path.IsEmpty then
        g.[10] <- 0x48uy                                               // "H"
        g.[11] <- byte (List.length path)
        let r = radBytes path
        for i in 0 .. min 3 (r.Length - 1) do g.[12 + i] <- r.[i]
    g

/// Branch for spec "A+[B+C]+-" at path.
let rec buildBranch (name: string) (path: int list) =
    let ports =
        Edid.mstPorts name
        |> Array.mapi (fun i m ->
            match Edid.mstHub m with
            | Some inner ->
                let p = Port(i + 1, None)
                p.Child <- Some(buildBranch inner (path @ [ i + 1 ]))
                p.LastChild <- Some inner
                p
            | None -> Port(i + 1, (if m = "-" || m = "" then None else Some(Edid.external ("dp:" + m)))))
    Branch(name, ports, path, guidOf path)

let private build (k: DpSink) = buildBranch k.Spec.Name []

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

/// Every branch of the tree, the dock first.
let rec allBranches (b: Branch) =
    seq { yield b
          for p in b.Ports do
              match p.Child with
              | Some c -> yield! allBranches c
              | None -> () }

/// Port path as people write it: "2" on the dock, "2.1" on the hub behind it.
let pathName (path: int list) = path |> List.map string |> String.concat "."

/// Link bandwidth in PBN (54/64 MBps units) of the upstream link: trained
/// rate/lanes, else the receiver's maximum (8b/10b: rate * lanes * 32).
let private linkPbn (k: DpSink) =
    let rate = if k.Dpcd.[0x100] <> 0uy then int k.Dpcd.[0x100] else int (Link.maxRate k)
    let lanes = match int (k.Dpcd.[0x101] &&& 0x1Fuy) with 0 -> Link.maxLanes k | n -> n
    rate * lanes * 32

let private allocated (b: Branch) (exceptVcpi: int) =
    b.Allocs |> Seq.sumBy (fun kv -> if kv.Key = exceptVcpi then 0 else snd kv.Value)

/// PBN already allocated on the link out of port n of the branch.
let private allocatedOn (b: Branch) (n: int) (exceptVcpi: int) =
    b.Allocs |> Seq.sumBy (fun kv -> if kv.Key = exceptVcpi || fst kv.Value <> n then 0 else snd kv.Value)

/// A downstream link of a branch (to a monitor or a hub): DP 1.2 HBR2 x4.
let private HopPbn = 0x14 * 4 * 32

// ------------------------------------------------ downstream monitors ----

/// DPCD of the SST monitor on a port (DP 1.2, HBR2 x4; behind a dsc=1
/// dock a DP 1.4 monitor with DSC 1.2 + FEC, as the dock's own caps).
let private portDpcd (k: DpSink) (p: Port) (a: int) =
    let dsc = if k.Knobs.Dsc && p.Spec.IsSome then Dsc.capByte k a else None
    match p.Child, a with
    | Some _, 0x005 -> 0x01uy                                          // DFP present
    | Some _, 0x021 -> 0x01uy                                          // MSTM_CAP
    | Some c, a when a >= 0x030 && a < 0x040 -> c.Guid.[a - 0x030]
    | _ when dsc.IsSome -> dsc.Value
    | _ ->
    match a with
    | 0x000 -> if k.Knobs.Dsc then 0x14uy else 0x12uy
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

let private nakFrom (guid: byte[]) (reqType: int) (reason: byte) =
    Array.concat [ [| 0x80uy ||| byte reqType |]; guid; [| reason; 0uy |] ]

let private NAK_BAD_PARAM = 4uy
let private NAK_ALLOCATE_FAIL = 10uy
let private NAK_I2C_NAK = 9uy

let private portOf (b: Branch) (n: int) = b.Ports |> Array.tryFind (fun p -> p.Num = n)

let private linkAddress (b: Branch) =
    let out = ResizeArray<byte>()
    out.Add 0x01uy
    out.AddRange b.Guid
    out.Add(byte (b.Ports.Length + 1))
    // input port 0: upstream, the source (dock) or a branch (hub); message
    // capable, DP plug status
    out.Add(0x80uy ||| ((if b.Path.IsEmpty then 1uy else 2uy) <<< 4))
    out.Add 0xC0uy
    for p in b.Ports do
        match p.Child with
        | Some c ->
            out.Add((2uy <<< 4) ||| byte (p.Num &&& 0xF))               // MST branch
            out.Add 0xC0uy                                              // message capable, ddps
            out.Add 0x12uy
            out.AddRange c.Guid
            out.Add 0x11uy
        | None ->
            let peer = if p.Connected then 3uy else 0uy                // SST sink / none
            out.Add((peer <<< 4) ||| byte (p.Num &&& 0xF))
            out.Add(if p.Connected then 0x40uy else 0uy)                // ddps
            out.Add(if p.Connected then 0x12uy else 0uy)                // dpcd revision
            out.AddRange(Array.zeroCreate<byte> 16)                     // peer GUID (SST sink: none)
            out.Add(if p.Connected then 0x11uy else 0uy)                // 1 SDP stream, 1 sink
    out.ToArray()

/// The branch at path below root, with the (branch, port) hops leading to it.
let private route (root: Branch) (path: int list) =
    let rec go (b: Branch) hops rest =
        match rest with
        | [] -> Some(b, List.rev hops)
        | n :: tl ->
            match portOf b n with
            | Some p when p.Child.IsSome -> go p.Child.Value ((b, n) :: hops) tl
            | _ -> None
    go root [] path

/// A request for the branch at path (root = the dock).  Path messages
/// (ALLOCATE_PAYLOAD) are acted on by every branch on the way: each
/// allocates the stream on its link toward the target.
let private handle (g: Gpu) (k: DpSink) (root: Branch) (path: int list) (msg: byte[]) : byte[] =
    let t = int msg.[0] &&& 0x7F
    let arg i = if i < msg.Length then int msg.[i] else 0
    match route root path with
    | None -> nakFrom Guid t NAK_BAD_PARAM                              // no branch there
    | Some(b, hops) ->
    let nak = nakFrom b.Guid
    let port () = portOf b (arg 1 >>> 4)
    /// PBN still free on every link from the source to port n of b.
    let headroom (n: int) (vcpi: int) =
        (linkPbn k - allocated root vcpi)
        :: (HopPbn - allocatedOn b n vcpi)
        :: [ for (hb, hn) in hops -> HopPbn - allocatedOn hb hn vcpi ]
        |> List.min
    match t with
    | 0x01 -> linkAddress b
    | 0x10 ->                                                           // ENUM_PATH_RESOURCES
        match port () with
        | Some p ->
            let full = if p.Connected then min (linkPbn k) HopPbn else 0
            let avail = if p.Connected then max 0 (headroom p.Num -1) else 0
            [| 0x10uy; byte (p.Num <<< 4); byte (full >>> 8); byte full; byte (avail >>> 8); byte avail |]
        | None -> nak t NAK_BAD_PARAM
    | 0x11 ->                                                           // ALLOCATE_PAYLOAD
        let vcpi = arg 2 &&& 0x7F
        let pbn = (arg 3 <<< 8) ||| arg 4
        match port () with
        | Some p when pbn = 0 ->
            b.Allocs.Remove vcpi |> ignore
            for (hb, _) in hops do hb.Allocs.Remove vcpi |> ignore
            [| 0x11uy; byte (p.Num <<< 4); byte vcpi; 0uy; 0uy |]
        | Some p when p.Connected && vcpi >= 1 && pbn <= headroom p.Num vcpi ->
            b.Allocs.[vcpi] <- (p.Num, pbn)
            for (hb, hn) in hops do hb.Allocs.[vcpi] <- (hn, pbn)
            [| 0x11uy; byte (p.Num <<< 4); byte vcpi; byte (pbn >>> 8); byte pbn |]
        | Some p when p.Connected ->
            log g $"ALLOCATE_PAYLOAD port {pathName (path @ [ p.Num ])} vcpi {vcpi} pbn {pbn} refused: the path has {headroom p.Num vcpi} PBN left"
            nak t NAK_ALLOCATE_FAIL
        | _ -> nak t NAK_BAD_PARAM
    | 0x12 ->                                                           // QUERY_PAYLOAD
        let vcpi = arg 2 &&& 0x7F
        match port (), b.Allocs.TryGetValue vcpi with
        | Some p, (true, (_, pbn)) -> [| 0x12uy; byte (p.Num <<< 4); byte (pbn >>> 8); byte pbn |]
        | Some p, _ -> [| 0x12uy; byte (p.Num <<< 4); 0uy; 0uy |]
        | _ -> nak t NAK_BAD_PARAM
    | 0x14 ->                                                           // CLEAR_PAYLOAD_ID_TABLE (broadcast)
        for x in allBranches b do x.Allocs.Clear()
        [| 0x14uy |]
    | 0x20 ->                                                           // REMOTE_DPCD_READ
        match port () with
        | Some p when p.Connected ->
            let a = ((arg 1 &&& 0xF) <<< 16) ||| (arg 2 <<< 8) ||| arg 3
            let n = arg 4
            Array.append [| 0x20uy; byte p.Num; byte n |] (Array.init n (fun i -> portDpcd k p (a + i)))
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
        | Some p when p.Spec.IsSome ->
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
        | Some p when p.Spec.IsSome ->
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
                        let path = [ for i in 0 .. lct - 2 -> (int buf.[1 + i / 2] >>> (if i % 2 = 0 then 4 else 0)) &&& 0xF ]
                        let rep = handle g k b path msg
                        let t = int msg.[0] &&& 0x7F
                        let hex = msg |> Array.map (fun x -> x.ToString("x2")) |> String.concat " "
                        let at = if path.IsEmpty then "" else $" at hub {pathName path}"
                        if rep.[0] &&& 0x80uy <> 0uy then log g $"{reqName t}{at} -> NAK reason {rep.[17]} (request {hex})"
                        elif g.Opts.HwLint then
                            log g $"{reqName t}{at} seq {seqno} -> ack {rep.Length} bytes (queued {b.RepQueue.Count} chunks, rdy={k.Link.DevIrq &&& DOWN_REP_MSG_RDY <> 0uy})"
                        // the reply comes from the addressed branch: same LCT/RAD
                        for c in chunksAt path false pathMsg seqno rep do b.RepQueue.Enqueue c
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
        | 0x060 when k.Knobs.Dsc -> Some 0x03uy                       // DSC decompression + passthrough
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
        for x in allBranches b do
            x.Allocs.Clear()
            for p in x.Ports do p.PhyUp <- true; Array.fill p.Dpcd 0 p.Dpcd.Length 0uy
    | _ -> ()

// ------------------------------------------------ downstream hotplug ----

/// CONNECTION_STATUS_NOTIFY up request for port p (broadcast).
/// CONNECTION_STATUS_NOTIFY up request (broadcast; drm finds the branch
/// by the GUID in it) for port p of branch b, sent up through the dock.
let private notify (g: Gpu) (k: DpSink) (b: Branch) (p: Port) =
    let root = branchOf k
    if k.Dpcd.[0x111] &&& 0x03uy = 0x03uy then                         // MST_EN + UP_REQ_EN
        let st =
            match p.Child, p.Spec with
            | Some _, _ -> 0x20uy ||| 0x10uy ||| 2uy                   // DP plug, message capable, MST branch
            | None, Some _ -> 0x20uy ||| 3uy                            // DP plug, SST sink
            | None, None -> 0uy
        let body = Array.concat [ [| 0x02uy; byte (p.Num <<< 4) |]; b.Guid; [| st |] ]
        for c in chunks true false root.UpSeq body do root.UpQueue.Enqueue c
        root.UpSeq <- root.UpSeq ^^^ 1
        presentUp g k root
    else Hpd.irqHpd g k

/// What goes into a downstream port.
type Plug =
    | Monitor of Edid.SinkSpec
    /// An MST hub, spec "B+C+..." (its own ports).
    | Hub of string
    | Nothing

/// Port at "2" / "2.1" (dotted output-port path from the dock).
let portAt (k: DpSink) (path: int list) =
    match List.rev path with
    | [] -> None
    | n :: revParent ->
        let parent = List.rev revParent
        let rec go (b: Branch) rest =
            match rest with
            | [] -> portOf b n |> Option.map (fun p -> b, p)
            | m :: tl ->
                match portOf b m with
                | Some q when q.Child.IsSome -> go q.Child.Value tl
                | _ -> None
        go (branchOf k) parent

let parsePath (text: string) = text.Split('.') |> Array.map int |> List.ofArray

/// Control: plug something into / pull it from downstream port path.
let plugAt (g: Gpu) (k: DpSink) (path: int list) (what: Plug) =
    match portAt k path with
    | None -> failwith $"no downstream port {pathName path}"
    | Some(b, p) ->
        let wasOn = p.Connected
        p.Spec <- None
        p.Child <- None
        (match what with
         | Monitor s -> p.Spec <- Some s; p.Last <- Some s
         | Hub spec ->
             Edid.external ("mst:" + spec) |> ignore                      // validate
             p.Child <- Some(buildBranch spec (b.Path @ [ p.Num ]))
             p.LastChild <- Some spec
         | Nothing -> ())
        p.Segment <- 0; p.Offset <- 0
        p.PhyUp <- true
        Array.fill p.Dpcd 0 p.Dpcd.Length 0uy
        if wasOn <> p.Connected || what <> Nothing then
            let n = pathName path
            log g ($"port {n} " + (match what with
                                   | Monitor s -> "plugged " + s.Name
                                   | Hub spec -> "plugged hub [" + spec + "]"
                                   | Nothing -> "unplugged"))
            if k.Connected then notify g k b p
        p

/// Control: monitor on the dock's downstream port n unplugged / plugged.
let setPort (g: Gpu) (k: DpSink) (n: int) (spec: Edid.SinkSpec option) =
    plugAt g k [ n ] (match spec with Some s -> Monitor s | None -> Nothing)

// ------------------------------------------------------- dump / seed ----

/// Branch state a dock keeps across a driver handoff (firmware -> OS, kexec):
/// which monitor sits on each downstream port, their DPCD as the source left
/// it (SET_POWER ...), the VC payload table / allocations / ACT status, and
/// the streams the source had running.  The branch's own DPCD (MSTM_CTRL,
/// payload-table writes) is part of the sink's DPCD dump.  Sideband traffic
/// in flight is not kept (the handoff happens with the channel idle).
let writeState (w: System.Text.Json.Utf8JsonWriter) (k: DpSink) =
    let hex2 (v: byte) = "0x" + v.ToString("x2")
    let rec writeBranch (b: Branch) =
        w.WriteStartArray("ports")
        for p in b.Ports do
            w.WriteStartObject()
            w.WriteNumber("port", p.Num)
            (match p.Spec with Some s -> w.WriteString("monitor", s.Name) | None -> w.WriteNull("monitor"))
            (match p.Last with Some s -> w.WriteString("last", s.Name) | None -> w.WriteNull("last"))
            w.WriteBoolean("phy_up", p.PhyUp)
            w.WriteStartObject("dpcd")
            for a in 0 .. p.Dpcd.Length - 1 do
                if p.Dpcd.[a] <> 0uy then w.WriteString("0x" + a.ToString("x3"), hex2 p.Dpcd.[a])
            w.WriteEndObject()
            match p.Child with
            | Some c ->
                w.WriteStartObject("hub")
                w.WriteString("name", c.Name)
                writeBranch c
                w.WriteEndObject()
            | None -> ()
            w.WriteEndObject()
        w.WriteEndArray()
        w.WriteStartObject("allocs")
        for kv in b.Allocs do
            let port, pbn = kv.Value
            w.WriteStartObject(string kv.Key)
            w.WriteNumber("port", port)
            w.WriteNumber("pbn", pbn)
            w.WriteEndObject()
        w.WriteEndObject()
    let b = branchOf k
    w.WriteStartObject("mst")
    writeBranch b
    w.WriteStartObject("slots")
    for i in 1 .. 63 do
        if b.Slots.[i] <> 0uy then w.WriteNumber(string i, int b.Slots.[i])
    w.WriteEndObject()
    w.WriteNumber("table_status", int b.TableStatus)
    w.WriteStartArray("streams")
    for t in b.Streams do w.WriteNumberValue t
    w.WriteEndArray()
    w.WriteEndObject()

/// Seed: put the dock (and any hubs behind it) back as dumped.
let seedState (g: Gpu) (k: DpSink) (mst: System.Text.Json.JsonElement) =
    let parseHex (s: string) = System.Convert.ToInt32(s.Substring 2, 16)
    let specOf (e: System.Text.Json.JsonElement) =
        if e.ValueKind = System.Text.Json.JsonValueKind.String then Some(Edid.external ("dp:" + e.GetString()))
        else None
    let rec seedBranch (b: Branch) (e: System.Text.Json.JsonElement) =
        for pe in e.GetProperty("ports").EnumerateArray() do
            match portOf b (pe.GetProperty("port").GetInt32()) with
            | Some p ->
                p.Spec <- specOf (pe.GetProperty "monitor")
                p.Last <- specOf (pe.GetProperty "last")
                p.PhyUp <- pe.GetProperty("phy_up").GetBoolean()
                Array.fill p.Dpcd 0 p.Dpcd.Length 0uy
                for d in pe.GetProperty("dpcd").EnumerateObject() do
                    let a = parseHex d.Name
                    if a < p.Dpcd.Length then p.Dpcd.[a] <- byte (parseHex (d.Value.GetString()))
                match pe.TryGetProperty "hub" with
                | true, he ->
                    let name = he.GetProperty("name").GetString()
                    let c =
                        match p.Child with
                        | Some c when c.Name = name -> c
                        | _ -> buildBranch name (b.Path @ [ p.Num ])
                    p.Child <- Some c
                    p.LastChild <- Some name
                    seedBranch c he
                | _ -> p.Child <- None
            | None ->
                g.Log("[vfio-fakegpu] i915 seed-state warning: mst port "
                      + pathName (b.Path @ [ pe.GetProperty("port").GetInt32() ]) + " not on this dock")
        b.Allocs.Clear()
        for al in e.GetProperty("allocs").EnumerateObject() do
            b.Allocs.[int al.Name] <- (al.Value.GetProperty("port").GetInt32(), al.Value.GetProperty("pbn").GetInt32())
    let b = branchOf k
    seedBranch b mst
    Array.fill b.Slots 0 64 0uy
    for sl in mst.GetProperty("slots").EnumerateObject() do
        let i = int sl.Name
        if i >= 1 && i <= 63 then b.Slots.[i] <- byte (sl.Value.GetInt32())
    b.TableStatus <- byte (mst.GetProperty("table_status").GetInt32())
    b.Streams.Clear()
    for t in mst.GetProperty("streams").EnumerateArray() do b.Streams.Add(t.GetInt32())
    b.RepQueue.Clear(); b.RepCur <- [||]; b.UpQueue.Clear(); b.UpCur <- [||]
    b.ReqLen <- 0; b.ReqMsg.Clear()
    let mons = allBranches b |> Seq.sumBy (fun x -> x.Ports |> Array.filter (fun p -> p.Spec.IsSome) |> Array.length)
    let hubs = Seq.length (allBranches b) - 1
    log g ($"seeded: {mons} monitor(s)" + (if hubs > 0 then $" ({hubs} hub(s))" else "")
           + $", {b.Allocs.Count} payload(s), {b.Streams.Count} stream(s)")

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
            // DSC: the pipe's VDSC engine compresses to PPS_1 bits_per_pixel (u6.4)
            let dsc = g.U32(Dsc.dssCtl2 pipe) &&& (1u <<< 31) <> 0u
            let bpp =
                if dsc then float (g.U32(0x78074 + 0x200 * pipe) &&& 0x3FFu) / 16.0
                else float (3 * (match (func >>> 20) &&& 7u with 1u -> 10 | 2u -> 6 | 3u -> 12 | _ -> 8))
            let rate = int k.Dpcd.[0x100]
            let lanes = int (k.Dpcd.[0x101] &&& 0x1Fuy)
            // follow the VCPI's allocation from the dock through any hubs
            let rec sinkOf (x: Branch) (vcpi: int) =
                match x.Allocs.TryGetValue vcpi with
                | true, (port, pbn) ->
                    match portOf x port with
                    | Some p when p.Child.IsSome -> sinkOf p.Child.Value vcpi
                    | Some p -> Some(x.Path @ [ p.Num ], p), pbn
                    | None -> None, pbn
                // a hub replugged under a running stream has lost its
                // allocation: no picture, like a pulled monitor
                | _ when not x.Path.IsEmpty -> Some(x.Path, Port(0, None)), 0
                | _ -> None, 0
            let target =
                match List.tryItem idx allocs with
                | Some(vcpi, start, count) ->
                    let sink, pbn = sinkOf b vcpi
                    Some(vcpi, start, count, sink, pbn)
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
                      | Some(_, p) when p.Spec.IsNone -> ()     // monitor pulled while streaming: nothing to show, not a source error
                      | Some(path, p) ->
                          let s = p.Spec.Value
                          // the EDID's modes, plus 640x480@60, which every DP sink must take (DP 1.2 5.2.1.2)
                          let modes = s.Modes @ [ List.head Edid.dmtEstablished ]
                          if not (modes |> List.exists (fun m -> m.HActive = ht && m.VActive = vt && m.HTotal = htot && m.VTotal = vtot)) then
                              yield $"port {pathName path} monitor ({s.Name}) has no {ht}x{vt} mode with totals {htot}x{vtot}"
                          if rate > 0 && lanes > 0 then
                              match Timing.pixelClockKHz g pipe with
                              | Some khz ->
                                  let need = khz * bpp / 8.0 / (float rate * 27000.0 * float lanes / 64.0)
                                  if float tu + 0.001 < need then yield $"stream needs {need:F2} slots, has {tu}"
                              | None -> ()
                              let pbnDiv = rate * lanes / 2
                              if pbn > count * pbnDiv then yield $"VCPI {vcpi} PBN {pbn} exceeds its {count} slots ({count * pbnDiv} PBN)"
                          // DSC to this monitor: told (DSC_ENABLE over REMOTE_DPCD_WRITE),
                          // the PPS SDP with the stream, FEC on the dock link (8b/10b)
                          let sinkDsc = p.Dpcd.[0x160] &&& 1uy <> 0uy
                          let fec = tp &&& (1u <<< 30) <> 0u
                          if dsc && not sinkDsc then yield $"port {pathName path}: source compresses, monitor DSC_ENABLE=0"
                          if sinkDsc && not dsc then yield $"port {pathName path}: monitor expects DSC, stream is uncompressed"
                          if dsc && g.U32(0x60200 + 0x1000 * pipe) &&& (1u <<< 24) = 0u then yield "compressed stream without PPS SDP"
                          if dsc && not fec then yield "DSC without FEC on the dock link"
                          if fec && k.Dpcd.[0x120] &&& 1uy = 0uy then yield "FEC on the dock link, dock not FEC_READY" ]
            let ok = problems.IsEmpty
            let state =
                match target with
                | Some(vcpi, start, count, Some(path, _), _) when ok ->
                    $"port {pathName path}: picture {ht}x{vt} from pipe {pipe} (VCPI {vcpi}, slots {start}+{count}"
                    + (if dsc then $", dsc {bpp} bpp)" else ")")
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
