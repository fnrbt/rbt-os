/// HDCP 1.4 over DP and HDMI, source and sink, as i915's intel_hdcp.c drives
/// it on display 12+ (per-transcoder HDCP registers):
///
///   source  HDCP_KEY_CONF/STATUS (key load from "fuses", Aksv to the PCH),
///           TRANS_HDCP_{CONF,ANINIT,ANLO,ANHI,BKSVLO,BKSVHI,RPRIME,STATUS}:
///           An capture, authentication (Km from the source's device keys
///           and the Bksv, then hdcpBlockCipher -> Ks/R0/M0), R0'/Ri'
///           comparison, encryption from the next frame on, Ri per frame.
///   sink    DP: DPCD 0x68000 (Bksv, R0', Aksv, An, Bcaps, Bstatus, Binfo);
///           HDMI: DDC slave 0x3A (Bksv, Ri', Aksv, An, Bcaps, Bstatus).
///           The sink computes its own Km from its device keys and the Aksv it
///           received; Ri' follows the frames the source encrypts.
///
/// Aksv never passes through software: i915 writes zeros with
/// DP_AUX_CH_CTL AKSV_SELECT / GMBUS0 AKSV_SELECT and the hardware substitutes
/// the key-loaded Aksv (Aux.fs / Gmbus.fs call `aksvBytes`).
///
/// The cipher is the real one (HdcpCipher.fs, checked against the spec test
/// vectors); the device keys come from our own fake licensing authority, so
/// source and sink agree on Km exactly when the protocol was followed.
/// Not modelled: repeaters (KSV list / V'), HDCP 2.x (no MEI), Enhanced Ri.
module FakeGpu.Hdcp

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open FakeGpu.Regs

let KEY_CONF = 0x66C00
let KEY_STATUS = 0x66C04
let AKSV_LO = 0x66C10
let AKSV_HI = 0x66C14
let REP_CTL = 0x66D00

let private KEY_LOAD_TRIGGER = 1u <<< 8
let private CLEAR_KEYS_TRIGGER = 1u <<< 30
let private AKSV_SEND_TRIGGER = 1u <<< 31
let private FUSE_DONE = 1u <<< 5
let private KEY_LOAD_STATUS = 1u <<< 1
let private KEY_LOAD_DONE = 1u

let private ST_AUTH = 1u <<< 21
let private ST_ENC = 1u <<< 20
let private ST_RI_MATCH = 1u <<< 19
let private ST_R0_READY = 1u <<< 18
let private ST_AN_READY = 1u <<< 17

let private TRANS_DDI_HDCP_SIGNALLING = 1u <<< 9

/// TRANS_HDCP_* block of transcoder A..D (stride 0x100) and register offset.
let private transOf (reg: int) =
    if reg >= 0x66400 && reg < 0x66800 && (reg &&& 0xFF) <= 0x1C then ValueSome((reg - 0x66400) >>> 8, reg &&& 0xFF)
    else ValueNone

let isHdcpReg (reg: int) =
    (transOf reg).IsSome || reg = KEY_CONF || reg = KEY_STATUS || reg = AKSV_LO || reg = AKSV_HI

// ---------------------------------------------------------------- state ----

/// Result of authentication on one side.
type Session = { Ks: uint64; R0: uint16; M0: uint64; Repeater: bool }

type private Source() =
    member val AnSeed = 0x484443505F414E31UL with get, set
    member val An = 0UL with get, set
    member val AnReady = false with get, set
    member val Session : Session option = None with get, set
    member val RPrime = 0u with get, set
    /// Pipe frame counter value from which frames are encrypted.
    member val EncFrom : uint32 voption = ValueNone with get, set

type private Global() =
    member val KeysLoaded = false with get, set
    member val AksvSent = false with get, set
    member val Src : Source[] = Array.init 4 (fun _ -> Source())
    member val Trackers = Dictionary<struct (uint64 * uint64 * bool), HdcpCipher.RiTracker>()
    member val LogCount = 0 with get, set

/// Receiver state (lives with the monitor: reset when it is unplugged).
type private Sink() =
    member val An : byte[] = Array.zeroCreate 8 with get, set
    member val Aksv : byte[] = Array.zeroCreate 5 with get, set
    member val Session : Session option = None with get, set
    member val R0At = Int64.MaxValue with get, set
    /// DDC slave cursor and the write cycle in progress (HDMI).
    member val Offset = 0 with get, set
    member val WriteLeft = 0 with get, set
    member val WriteAksv = false with get, set
    member val WritePos = 0 with get, set

let private globals = ConditionalWeakTable<Gpu, Global>()
let private sinks = ConditionalWeakTable<DpSink, Sink>()
let private st (g: Gpu) = globals.GetValue(g, fun _ -> Global())
let private sinkOf (k: DpSink) = sinks.GetValue(k, fun _ -> Sink())

/// The monitor lost power / was unplugged: its HDCP state is gone.
let resetSink (k: DpSink) = sinks.AddOrUpdate(k, Sink())

let private log (g: Gpu) (msg: string) =
    let s = st g
    if s.LogCount < 200 then
        s.LogCount <- s.LogCount + 1
        g.Log("[vfio-fakegpu] i915 hdcp " + msg)

let private sourceKeys = lazy (HdcpCipher.deviceKeys HdcpCipher.SourceAksv)
let private sinkKeys = lazy (HdcpCipher.deviceKeys HdcpCipher.SinkBksv)

let private le (bytes: byte[]) =
    let mutable v = 0UL
    for i in bytes.Length - 1 .. -1 .. 0 do v <- (v <<< 8) ||| uint64 bytes.[i]
    v

let private bytesLe (v: uint64) (n: int) = Array.init n (fun i -> byte (v >>> (8 * i)))

let private transName (t: int) = string (char (int 'A' + t))

/// The Aksv the hardware puts on the wire (zeros until the keys were loaded
/// and sent to the PCH display, as i915 does in intel_hdcp_load_keys).
let aksvBytes (g: Gpu) =
    let s = st g
    if s.KeysLoaded && s.AksvSent then bytesLe HdcpCipher.SourceAksv 5 else Array.zeroCreate 5

// ------------------------------------------------------------- linkage ----

/// The sink transcoder `t` drives, if any (TRANS_DDI_FUNC_CTL enabled and
/// routed to the external port with a connected monitor).
let private sinkOfTrans (g: Gpu) (t: int) =
    match g.Ext with
    | Some k when k.Connected ->
        let func = g.U32(I915_TRANS_DDI_FUNC_CTL t)
        if func &&& (1u <<< 31) <> 0u && (func >>> 27) &&& 0xFu = g.ExtDdiSelect then Some k else None
    | _ -> None

let private framesSince (g: Gpu) (t: int) (from: uint32) =
    let d = int (g.Pipes.[t].FrameCount - from)
    if d < 0 then -1 else d

let private tracker (g: Gpu) (s: Session) =
    let key = struct (s.Ks, s.M0, s.Repeater)
    let tr = (st g).Trackers
    match tr.TryGetValue key with
    | true, t -> t
    | _ ->
        if tr.Count > 16 then tr.Clear()
        let t = HdcpCipher.RiTracker(s.Ks, s.Repeater, s.M0, s.R0)
        tr.[key] <- t
        t

/// Ri of a session after `frames` encrypted frames (R0 before the first).
let private riAt (g: Gpu) (s: Session) (frames: int) =
    if frames < 128 then s.R0 else (tracker g s).At(frames)

/// Encrypted frames sent so far on transcoder t (-1: not encrypting yet).
let private srcFrames (g: Gpu) (t: int) =
    match (st g).Src.[t].EncFrom with
    | ValueSome f -> framesSince g t f
    | ValueNone -> -1

let private srcRi (g: Gpu) (t: int) =
    match (st g).Src.[t].Session with
    | Some s -> riAt g s (max 0 (srcFrames g t))
    | None -> 0us

/// The transcoder currently encrypting towards sink k, with its frame count.
/// On HDMI the sink only sees encrypted frames with HDCP signalling on
/// (ENC_EN/ENC_DIS in the data islands).
let private feeding (g: Gpu) (k: DpSink) =
    seq { 0 .. 3 }
    |> Seq.tryPick (fun t ->
        let n = srcFrames g t
        if n >= 0 && sinkOfTrans g t = Some k
           && (k.Spec.Kind <> "hdmi" || g.U32(I915_TRANS_DDI_FUNC_CTL t) &&& TRANS_DDI_HDCP_SIGNALLING <> 0u)
        then Some(t, n) else None)

// ---------------------------------------------------------------- sink ----

let private sinkAuthenticate (g: Gpu) (k: DpSink) (sk: Sink) =
    let aksv = le sk.Aksv
    if HdcpCipher.ksvValid aksv then
        let km = HdcpCipher.km sinkKeys.Value aksv
        let struct (ks, r0, m0) = HdcpCipher.authenticate km false (le sk.An)
        sk.Session <- Some { Ks = ks; R0 = r0; M0 = m0; Repeater = false }
        sk.R0At <- g.CurNs + 100_000_000L          // R0' within 100 ms of Aksv
        log g ($"sink: Aksv 0x{aksv:x10} accepted, R0'=0x{r0:x4}")
    else
        sk.Session <- None
        sk.R0At <- Int64.MaxValue
        log g ($"sink: invalid Aksv 0x{aksv:x10} (not 20 ones), no R0'")

/// Ri' as the receiver reports it.
let private sinkRi (g: Gpu) (k: DpSink) (sk: Sink) =
    match sk.Session with
    | Some s when g.CurNs >= sk.R0At ->
        match feeding g k with
        | Some(_, n) -> riAt g s n
        | None -> s.R0
    | _ -> 0us

/// Receiver register byte in HDMI DDC (0x3A) offsets.
let private sinkByte (g: Gpu) (k: DpSink) (sk: Sink) (off: int) : byte =
    let bksv = bytesLe HdcpCipher.SinkBksv 5
    match off with
    | o when o < 5 -> bksv.[o]
    | 0x08 | 0x09 -> let ri = sinkRi g k sk in byte (ri >>> (8 * (off - 8)))
    | o when o >= 0x10 && o <= 0x14 -> sk.Aksv.[o - 0x10]
    | o when o >= 0x18 && o <= 0x1F -> sk.An.[o - 0x18]
    | 0x40 -> 0x80uy                    // Bcaps: HDMI_RESERVED (HDMI capable), no repeater
    | 0x42 -> 0x10uy                    // Bstatus[15:8]: HDMI_MODE
    | _ -> 0uy

let private sinkWriteByte (g: Gpu) (k: DpSink) (sk: Sink) (off: int) (v: byte) =
    if off >= 0x18 && off <= 0x1F then sk.An.[off - 0x18] <- v
    elif off >= 0x10 && off <= 0x14 then
        sk.Aksv.[off - 0x10] <- v
        if off = 0x14 then sinkAuthenticate g k sk     // last Aksv byte starts authentication

/// HDMI DDC (GMBUS) access to slave 0x3A.
let ddcRead (g: Gpu) (k: DpSink) (index: int voption) (count: int) =
    let sk = sinkOf k
    match index with ValueSome i -> sk.Offset <- i | ValueNone -> ()
    let data = Array.init count (fun i -> sinkByte g k sk ((sk.Offset + i) &&& 0xFF))
    sk.Offset <- (sk.Offset + count) &&& 0xFF
    data

/// Start of a DDC write cycle of `count` bytes; with an index cycle the
/// offset comes from GMBUS1, otherwise it is the first data byte.
let ddcWriteBegin (g: Gpu) (k: DpSink) (index: int voption) (count: int) (aksvSelect: bool) =
    let sk = sinkOf k
    sk.WriteLeft <- count
    sk.WriteAksv <- aksvSelect
    sk.WritePos <- 0
    match index with
    | ValueSome i -> sk.Offset <- i
    | ValueNone -> sk.Offset <- -1                   // next byte is the offset

/// Up to four bytes of a DDC write cycle (one GMBUS3 dword).
let ddcWriteData (g: Gpu) (k: DpSink) (dword: uint32) =
    let sk = sinkOf k
    let mutable i = 0
    while sk.WriteLeft > 0 && i < 4 do
        let b = byte (dword >>> (8 * i))
        if sk.Offset < 0 then sk.Offset <- int b
        else
            let b = if sk.WriteAksv then (let a = aksvBytes g in if sk.WritePos < 5 then a.[sk.WritePos] else b) else b
            sinkWriteByte g k sk sk.Offset b
            sk.WritePos <- sk.WritePos + 1
            sk.Offset <- (sk.Offset + 1) &&& 0xFF
        sk.WriteLeft <- sk.WriteLeft - 1
        i <- i + 1

/// DP: DPCD 0x68000.. (DP HDCP 1.3 receiver registers).
let isDpcd (a: int) = a >= 0x68000 && a < 0x68100

let dpcdRead (g: Gpu) (k: DpSink) (a: int) : byte =
    let sk = sinkOf k
    match a - 0x68000 with
    | o when o < 5 -> sinkByte g k sk o                 // Bksv
    | 0x05 | 0x06 -> sinkByte g k sk (a - 0x68000 - 5 + 8)   // R0'
    | o when o >= 0x07 && o <= 0x0B -> sk.Aksv.[o - 7]
    | o when o >= 0x0C && o <= 0x13 -> sk.An.[o - 0x0C]
    | 0x28 -> 0x01uy                                    // Bcaps: HDCP_CAPABLE
    | 0x29 ->                                           // Bstatus
        let r0Ready = sk.Session.IsSome && g.CurNs >= sk.R0At
        let failure =
            (st g).Src
            |> Array.mapi (fun t s -> t, s)
            |> Array.exists (fun (t, s) ->
                srcFrames g t >= 0 && sinkOfTrans g t = Some k
                && (k.Link.Lost || (match sk.Session, s.Session with
                                    | Some a, Some b -> a.Ks <> b.Ks
                                    | _ -> true)))
        (if r0Ready then 0x02uy else 0uy) ||| (if failure then 0x04uy else 0uy)
    | _ -> 0uy

let dpcdWrite (g: Gpu) (k: DpSink) (a: int) (v: byte) =
    let sk = sinkOf k
    match a - 0x68000 with
    | o when o >= 0x07 && o <= 0x0B -> sinkWriteByte g k sk (o - 7 + 0x10) v
    | o when o >= 0x0C && o <= 0x13 -> sinkWriteByte g k sk (o - 0x0C + 0x18) v
    | _ -> ()

// -------------------------------------------------------------- source ----

let private srcStatus (g: Gpu) (t: int) =
    let s = (st g).Src.[t]
    let n = srcFrames g t
    (if s.AnReady then ST_AN_READY else 0u)
    ||| (if s.Session.IsSome then ST_R0_READY else 0u)
    ||| (if s.Session.IsSome && s.RPrime &&& 0xFFFFu = uint32 (srcRi g t) then ST_RI_MATCH else 0u)
    ||| (if n >= 0 then ST_ENC ||| ST_AUTH ||| (uint32 (n &&& 0xFF) <<< 8) else 0u)

let read (g: Gpu) (reg: int) : uint32 =
    let s = st g
    if reg = KEY_STATUS then
        FUSE_DONE ||| (if s.KeysLoaded then KEY_LOAD_STATUS ||| KEY_LOAD_DONE else 0u)
    elif reg = AKSV_LO then (if s.KeysLoaded then uint32 HdcpCipher.SourceAksv else 0u)
    elif reg = AKSV_HI then (if s.KeysLoaded then uint32 (HdcpCipher.SourceAksv >>> 32) else 0u)
    else
        match transOf reg with
        | ValueSome(t, 0x08) -> if s.Src.[t].AnReady then uint32 s.Src.[t].An else 0u
        | ValueSome(t, 0x0C) -> if s.Src.[t].AnReady then uint32 (s.Src.[t].An >>> 32) else 0u
        | ValueSome(t, 0x1C) -> srcStatus g t
        | _ -> g.U32 reg

let private mix (x: uint64) =
    let mutable z = x + 0x9E3779B97F4A7C15UL
    z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
    z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
    z ^^^ (z >>> 31)

let write (g: Gpu) (reg: int) (v: uint32) =
    let s = st g
    if reg = KEY_CONF then
        if v &&& CLEAR_KEYS_TRIGGER <> 0u then
            s.KeysLoaded <- false
            s.AksvSent <- false
        if v &&& KEY_LOAD_TRIGGER <> 0u then s.KeysLoaded <- true
        if v &&& AKSV_SEND_TRIGGER <> 0u then s.AksvSent <- s.KeysLoaded
        g.Put(reg, v &&& ~~~(KEY_LOAD_TRIGGER ||| CLEAR_KEYS_TRIGGER ||| AKSV_SEND_TRIGGER))
    elif reg = KEY_STATUS || reg = AKSV_LO || reg = AKSV_HI then ()   // W1C status / read-only
    else
    match transOf reg with
    | ValueNone -> g.Put(reg, v)
    | ValueSome(t, off) ->
        let src = s.Src.[t]
        g.Put(reg, v)
        match off with
        | 0x04 -> src.AnSeed <- mix (src.AnSeed ^^^ uint64 v)                 // ANINIT
        | 0x18 ->                                                              // RPRIME
            src.RPrime <- v
            match src.Session with
            | Some ses when src.EncFrom.IsNone && v &&& 0xFFFFu = uint32 ses.R0 ->
                // R0 = R0': encryption starts with the next frame.
                src.EncFrom <- ValueSome(g.Pipes.[t].FrameCount + 1u)
                log g ($"trans {transName t}: R0' matches (0x{ses.R0:x4}), encryption from next frame")
            | Some ses when src.EncFrom.IsNone ->
                log g ($"trans {transName t}: R0' 0x{v &&& 0xFFFFu:x4} != R0 0x{ses.R0:x4}")
            | _ -> ()
        | 0x00 ->                                                              // CONF
            match v &&& 3u with
            | 0u ->
                if src.EncFrom.IsSome then log g ($"trans {transName t}: encryption off")
                src.AnReady <- false; src.Session <- None; src.EncFrom <- ValueNone; src.RPrime <- 0u
            | 1u ->
                src.An <- mix (src.AnSeed ^^^ uint64 g.CurNs)
                src.AnSeed <- mix src.An
                src.AnReady <- true; src.Session <- None; src.EncFrom <- ValueNone
            | _ when src.AnReady && s.KeysLoaded && src.Session.IsNone ->
                let bksv = uint64 (g.U32(reg + 0x10)) ||| (uint64 (g.U32(reg + 0x14) &&& 0xFFu) <<< 32)
                let rep = g.U32 REP_CTL &&& (1u <<< (31 - t)) <> 0u
                let km = HdcpCipher.km sourceKeys.Value bksv
                let struct (ks, r0, m0) = HdcpCipher.authenticate km rep src.An
                src.Session <- Some { Ks = ks; R0 = r0; M0 = m0; Repeater = rep }
                log g ($"trans {transName t}: auth Bksv 0x{bksv:x10} R0=0x{r0:x4}")
            | _ -> ()
        | _ -> ()
