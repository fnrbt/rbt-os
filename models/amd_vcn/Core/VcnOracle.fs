/// Executable pure-F# Linux-oracle hardware model for AMD VCN 2.2 (Cezanne
/// 1002:1638 — EliteBook 845 G8) and VCN 3.0 (Navi 22 1002:73DF — RX 6700 XT).
///
/// Validates:
///   - Decode RBC ring PACKET0 execution + ring wraparound + doorbell kicks
///   - Decode IB parameter parsing (MSG, BITSTREAM, DPB, DECODE_TARGET, FEEDBACK)
///   - Message-buffer decode state machine (CREATE / DECODE / DESTROY) for
///     H.264, HEVC, VP9, and AV1 (AV1 gated strictly to VCN 3.0 Navi 22!)
///   - DPB surface ownership tracking & zero-copy NV12/P010 target DMA generation
///   - Encode ring (VCN_ENC_CMD_IB / FENCE / TRAP) + RENCODE_IB_PARAM_* parsing
///     for H.264 & HEVC zero-copy encode (OP_INITIALIZE / OP_ENCODE / OP_CLOSE_SESSION)
///   - Monotonic fence completion & IH interrupt delivery (src 124 dec, 119 enc0)
module AmdVcn.VcnOracle

open System
open System.Collections.Generic

// ---- Register indices (matching drivers/graphics/amd/vcn_codec.fs) ---------

[<Literal>]
let REG_UVD_GPCOM_VCPU_CMD = 0x7873
[<Literal>]
let REG_UVD_GPCOM_VCPU_DATA0 = 0x7874
[<Literal>]
let REG_UVD_GPCOM_VCPU_DATA1 = 0x7875
[<Literal>]
let REG_UVD_LMI_RBC_RB_64BIT_BAR_LOW = 0x7A21
[<Literal>]
let REG_UVD_LMI_RBC_RB_64BIT_BAR_HIGH = 0x7A22
[<Literal>]
let REG_UVD_RBC_RB_RPTR = 0x7A23
[<Literal>]
let REG_UVD_RBC_RB_WPTR = 0x7A24
[<Literal>]
let REG_UVD_RBC_RB_CNTL = 0x7A25
[<Literal>]
let REG_UVD_LMI_RBC_IB_64BIT_BAR_LOW = 0x7A29
[<Literal>]
let REG_UVD_LMI_RBC_IB_64BIT_BAR_HIGH = 0x7A2A
[<Literal>]
let REG_UVD_RBC_IB_SIZE = 0x7A2B
[<Literal>]
let REG_UVD_LMI_RBC_IB_VMID = 0x7A2C
[<Literal>]
let REG_UVD_CONTEXT_ID = 0x7A30

[<Literal>]
let REG_UVD_RB_BASE_LO = 0x7867
[<Literal>]
let REG_UVD_RB_BASE_HI = 0x7868
[<Literal>]
let REG_UVD_RB_RPTR = 0x7869
[<Literal>]
let REG_UVD_RB_WPTR = 0x786A
[<Literal>]
let REG_UVD_RB_SIZE = 0x786B

[<Literal>]
let VCN22_DOORBELL_DEC = 0x1000
[<Literal>]
let VCN22_DOORBELL_ENC0 = 0x1008
[<Literal>]
let VCN30_DOORBELL_DEC = 0x1400
[<Literal>]
let VCN30_DOORBELL_ENC0 = 0x1408

// ---- Decode/Encode constants -----------------------------------------------

[<Literal>]
let RDECODE_IB_PARAM_MSG_HEADER = 0x00000001
[<Literal>]
let RDECODE_IB_PARAM_MSG_BUFFER = 0x00000000
[<Literal>]
let RDECODE_IB_PARAM_DPB_BUFFER = 0x00000001
[<Literal>]
let RDECODE_IB_PARAM_DECODE_TARGET_BUFFER = 0x00000002
[<Literal>]
let RDECODE_IB_PARAM_BITSTREAM_BUFFER = 0x00000003
[<Literal>]
let RDECODE_IB_PARAM_FEEDBACK_BUFFER = 0x00000004

[<Literal>]
let RDECODE_MSG_CREATE = 0x00000000
[<Literal>]
let RDECODE_MSG_DECODE = 0x00000001
[<Literal>]
let RDECODE_MSG_DESTROY = 0x00000002

[<Literal>]
let RDECODE_CODEC_H264_PERF = 0x00000001
[<Literal>]
let RDECODE_CODEC_HEVC = 0x00000007
[<Literal>]
let RDECODE_CODEC_VP9 = 0x00000009
[<Literal>]
let RDECODE_CODEC_AV1 = 0x00000010

[<Literal>]
let VCN_DEC_CMD_FENCE = 0x00000000
[<Literal>]
let VCN_DEC_CMD_TRAP = 0x00000001

[<Literal>]
let VCN_ENC_CMD_IB = 0x00000002
[<Literal>]
let VCN_ENC_CMD_FENCE = 0x00000003
[<Literal>]
let VCN_ENC_CMD_TRAP = 0x00000004

[<Literal>]
let RENCODE_IB_PARAM_SESSION_INFO = 0x00000001
[<Literal>]
let RENCODE_IB_PARAM_TASK_INFO = 0x00000002
[<Literal>]
let RENCODE_IB_PARAM_SESSION_INIT = 0x00000003
[<Literal>]
let RENCODE_IB_PARAM_RATE_CONTROL_SESSION_INIT = 0x00000006
[<Literal>]
let RENCODE_IB_PARAM_SPEC_MISC_H264 = 0x0000000B
[<Literal>]
let RENCODE_IB_PARAM_SPEC_MISC_HEVC = 0x00200001
[<Literal>]
let RENCODE_IB_PARAM_ENCODE_PARAMS = 0x0000000F
[<Literal>]
let RENCODE_IB_PARAM_VIDEO_BITSTREAM_BUFFER = 0x00000011
[<Literal>]
let RENCODE_IB_PARAM_FEEDBACK_BUFFER = 0x00000012
[<Literal>]
let RENCODE_IB_PARAM_OP_INITIALIZE = 0x01000001
[<Literal>]
let RENCODE_IB_PARAM_OP_CLOSE_SESSION = 0x01000002
[<Literal>]
let RENCODE_IB_PARAM_OP_ENCODE = 0x01000003

[<Literal>]
let RENCODE_ENCODE_STANDARD_HEVC = 0
[<Literal>]
let RENCODE_ENCODE_STANDARD_H264 = 1

[<Literal>]
let FEEDBACK_OK = 0u
[<Literal>]
let FEEDBACK_ERR_UNSUPPORTED = 0x80000001u
[<Literal>]
let FEEDBACK_ERR_BAD_SESSION = 0x80000002u
[<Literal>]
let FEEDBACK_ERR_BAD_BUFFER = 0x80000003u

type VcnGeneration =
    | Vcn22Cezanne    // PCI 1002:1638 (EliteBook 845 G8)
    | Vcn30Navi22     // PCI 1002:73DF (RX 6700 XT)

type VcnFault =
    | FaultAv1UnsupportedOnVcn22 of sessionHandle: uint32
    | FaultUnknownSession of sessionHandle: uint32
    | FaultSessionDestroyed of sessionHandle: uint32
    | FaultInvalidBuffer of reason: string
    | FaultInvalidIb of reason: string

/// Flat GART/VRAM DMA memory space backing rings, IBs, messages, bitstreams,
/// DPB buffers, and decoded/encoded surfaces for the hardware oracle.
type VcnMemory(sizeBytes: int) =
    let ram = Array.zeroCreate<byte> sizeBytes
    member _.Size = sizeBytes
    member _.ValidRange(gpa: uint64, len: int) =
        len >= 0 && gpa <= uint64 sizeBytes && uint64 len <= uint64 sizeBytes - gpa
    member this.ReadU32(gpa: uint64) : uint32 option =
        if not (this.ValidRange(gpa, 4)) then None
        else
            let i = int gpa
            let v =
                uint32 ram.[i]
                ||| (uint32 ram.[i + 1] <<< 8)
                ||| (uint32 ram.[i + 2] <<< 16)
                ||| (uint32 ram.[i + 3] <<< 24)
            Some v
    member this.WriteU32(gpa: uint64, v: uint32) : bool =
        if not (this.ValidRange(gpa, 4)) then false
        else
            let i = int gpa
            ram.[i] <- byte (v &&& 0xFFu)
            ram.[i + 1] <- byte ((v >>> 8) &&& 0xFFu)
            ram.[i + 2] <- byte ((v >>> 16) &&& 0xFFu)
            ram.[i + 3] <- byte ((v >>> 24) &&& 0xFFu)
            true
    member this.ReadByte(gpa: uint64) : byte option =
        if not (this.ValidRange(gpa, 1)) then None else Some ram.[int gpa]
    member this.WriteByte(gpa: uint64, b: byte) : bool =
        if not (this.ValidRange(gpa, 1)) then false
        else
            ram.[int gpa] <- b
            true
    member this.WriteSpan(gpa: uint64, data: byte[]) : bool =
        if not (this.ValidRange(gpa, data.Length)) then false
        else
            Buffer.BlockCopy(data, 0, ram, int gpa, data.Length)
            true

type DecodeSessionState =
    { SessionHandle: uint32
      StreamType: uint32
      Width: int
      Height: int
      mutable Active: bool
      mutable Destroyed: bool
      mutable FramesDecoded: int
      mutable BoundDpbAddr: uint64 }

type EncodeSessionState =
    { SessionHandle: uint32
      Standard: uint32
      Width: int
      Height: int
      mutable Active: bool
      mutable Closed: bool
      mutable FramesEncoded: int }

type VcnOracleDevice(gen: VcnGeneration, mem: VcnMemory) =
    let regs = Dictionary<int, uint32>()
    let decSessions = Dictionary<uint32, DecodeSessionState>()
    let encSessions = Dictionary<uint32, EncodeSessionState>()
    let faults = ResizeArray<VcnFault>()
    let mutable decFences = 0
    let mutable encFences = 0
    let mutable decIrqs = 0
    let mutable encIrqs = 0
    let mutable decDoorbellKicks = 0
    let mutable encDoorbellKicks = 0
    let mutable decMsgsProcessed = 0
    let mutable encOpsProcessed = 0

    let rdReg (idx: int) : uint32 =
        match regs.TryGetValue idx with
        | true, v -> v
        | _ -> 0u

    let wrReg (idx: int) (v: uint32) : unit =
        regs.[idx] <- v

    let u64 (lo: uint32) (hi: uint32) : uint64 =
        uint64 lo ||| (uint64 hi <<< 32)

    let decDoorbellOff =
        match gen with
        | Vcn22Cezanne -> VCN22_DOORBELL_DEC
        | Vcn30Navi22 -> VCN30_DOORBELL_DEC

    let encDoorbellOff =
        match gen with
        | Vcn22Cezanne -> VCN22_DOORBELL_ENC0
        | Vcn30Navi22 -> VCN30_DOORBELL_ENC0

    let codecSupportedOnGen (streamType: uint32) : bool =
        match streamType with
        | 0x00000001u | 0x00000007u | 0x00000009u -> true
        | 0x00000010u ->
            match gen with
            | Vcn30Navi22 -> true
            | Vcn22Cezanne -> false
        | _ -> false

    let writeFeedback (fbAddr: uint64) (status: uint32) (val0: uint32) (val1: uint32) =
        if fbAddr <> 0UL then
            mem.WriteU32(fbAddr, status) |> ignore
            mem.WriteU32(fbAddr + 4UL, val0) |> ignore
            mem.WriteU32(fbAddr + 8UL, val1) |> ignore

    let executeDecodeIb (ibAddr: uint64) (ibDwords: int) =
        if ibDwords <= 0 || ibDwords > 16384 || not (mem.ValidRange(ibAddr, ibDwords * 4)) then
            faults.Add(FaultInvalidIb "decode IB out of bounds")
        else
            let mutable msgAddr = 0UL
            let mutable bsAddr = 0UL
            let mutable dpbAddr = 0UL
            let mutable targetAddr = 0UL
            let mutable fbAddr = 0UL
            let mutable d0 = 0u
            let mutable d1 = 0u
            let mutable p = 0
            while p + 1 < ibDwords do
                let hdr = (mem.ReadU32(ibAddr + uint64 (p * 4))).Value
                let cnt = int ((hdr >>> 16) &&& 0x3FFFu) + 1
                let reg = int (hdr &&& 0xFFFFu)
                if p + 1 + cnt > ibDwords then
                    p <- ibDwords
                else
                    for i = 0 to cnt - 1 do
                        let v = (mem.ReadU32(ibAddr + uint64 ((p + 1 + i) * 4))).Value
                        let a = reg + i
                        if a = REG_UVD_GPCOM_VCPU_DATA0 then d0 <- v
                        elif a = REG_UVD_GPCOM_VCPU_DATA1 then d1 <- v
                        elif a = REG_UVD_GPCOM_VCPU_CMD then
                            let paramType = int ((v >>> 1) &&& 0x7FFFu)
                            let addr = u64 d0 d1
                            match paramType with
                            | RDECODE_IB_PARAM_MSG_BUFFER -> msgAddr <- addr
                            | RDECODE_IB_PARAM_BITSTREAM_BUFFER -> bsAddr <- addr
                            | RDECODE_IB_PARAM_DPB_BUFFER -> dpbAddr <- addr
                            | RDECODE_IB_PARAM_DECODE_TARGET_BUFFER -> targetAddr <- addr
                            | RDECODE_IB_PARAM_FEEDBACK_BUFFER -> fbAddr <- addr
                            | _ -> ()
                    p <- p + 1 + cnt

            if msgAddr = 0UL || not (mem.ValidRange(msgAddr, 64)) then
                faults.Add(FaultInvalidBuffer "missing or unmapped decode message buffer")
                writeFeedback fbAddr FEEDBACK_ERR_BAD_BUFFER 0u 0u
            else
                let hdrType = (mem.ReadU32(msgAddr + 4UL)).Value
                let msgType = (mem.ReadU32(msgAddr + 8UL)).Value
                let sessHandle = (mem.ReadU32(msgAddr + 12UL)).Value
                if hdrType <> uint32 RDECODE_IB_PARAM_MSG_HEADER then
                    faults.Add(FaultInvalidBuffer "bad RDECODE_IB_PARAM_MSG_HEADER")
                    writeFeedback fbAddr FEEDBACK_ERR_BAD_BUFFER 0u 0u
                else
                    decMsgsProcessed <- decMsgsProcessed + 1
                    match int msgType with
                    | RDECODE_MSG_CREATE ->
                        let streamType = (mem.ReadU32(msgAddr + 64UL)).Value
                        let width = int (mem.ReadU32(msgAddr + 72UL)).Value
                        let height = int (mem.ReadU32(msgAddr + 76UL)).Value
                        if not (codecSupportedOnGen streamType) then
                            faults.Add(FaultAv1UnsupportedOnVcn22 sessHandle)
                            writeFeedback fbAddr FEEDBACK_ERR_UNSUPPORTED streamType 0u
                        else
                            decSessions.[sessHandle] <-
                                { SessionHandle = sessHandle
                                  StreamType = streamType
                                  Width = width
                                  Height = height
                                  Active = true
                                  Destroyed = false
                                  FramesDecoded = 0
                                  BoundDpbAddr = 0UL }
                            writeFeedback fbAddr FEEDBACK_OK sessHandle streamType
                    | RDECODE_MSG_DESTROY ->
                        match decSessions.TryGetValue sessHandle with
                        | true, s when s.Active && not s.Destroyed ->
                            s.Active <- false
                            s.Destroyed <- true
                            s.BoundDpbAddr <- 0UL
                            writeFeedback fbAddr FEEDBACK_OK sessHandle 0u
                        | _ ->
                            faults.Add(FaultUnknownSession sessHandle)
                            writeFeedback fbAddr FEEDBACK_ERR_BAD_SESSION sessHandle 0u
                    | RDECODE_MSG_DECODE ->
                        match decSessions.TryGetValue sessHandle with
                        | false, _ ->
                            faults.Add(FaultUnknownSession sessHandle)
                            writeFeedback fbAddr FEEDBACK_ERR_BAD_SESSION sessHandle 0u
                        | true, s when s.Destroyed || not s.Active ->
                            faults.Add(FaultSessionDestroyed sessHandle)
                            writeFeedback fbAddr FEEDBACK_ERR_BAD_SESSION sessHandle 0u
                        | true, s ->
                            let streamType = (mem.ReadU32(msgAddr + 64UL)).Value
                            let width = int (mem.ReadU32(msgAddr + 72UL)).Value
                            let height = int (mem.ReadU32(msgAddr + 76UL)).Value
                            let bsdSize = int (mem.ReadU32(msgAddr + 80UL)).Value
                            let dtPitch = int (mem.ReadU32(msgAddr + 92UL)).Value
                            let dtUvOff = int (mem.ReadU32(msgAddr + 96UL)).Value
                            let bitDepth = int (mem.ReadU32(msgAddr + 112UL)).Value
                            if not (codecSupportedOnGen streamType) then
                                faults.Add(FaultAv1UnsupportedOnVcn22 sessHandle)
                                writeFeedback fbAddr FEEDBACK_ERR_UNSUPPORTED streamType 0u
                            elif bsAddr = 0UL || targetAddr = 0UL || bsdSize <= 0 || not (mem.ValidRange(bsAddr, bsdSize)) then
                                faults.Add(FaultInvalidBuffer "bitstream or target buffer invalid")
                                writeFeedback fbAddr FEEDBACK_ERR_BAD_BUFFER 0u 0u
                            elif dtPitch < width || not (mem.ValidRange(targetAddr, dtUvOff + dtPitch)) then
                                faults.Add(FaultInvalidBuffer "decode target NV12/P010 buffer too small")
                                writeFeedback fbAddr FEEDBACK_ERR_BAD_BUFFER 0u 0u
                            else
                                // Compute checksum directly over zero-copy bitstream DMA memory
                                let mutable csum = 0x811C9DC5u
                                for k = 0 to bsdSize - 1 do
                                    let b = (mem.ReadByte(bsAddr + uint64 k)).Value
                                    csum <- (csum ^^^ uint32 b) * 0x01000193u
                                // Bind DPB ownership and synthesize zero-copy NV12/P010 output directly into targetAddr
                                s.BoundDpbAddr <- dpbAddr
                                s.FramesDecoded <- s.FramesDecoded + 1
                                let yVal = byte (0x10u + ((csum + uint32 s.FramesDecoded) &&& 0xDFu))
                                let uVal = byte (0x80u + ((streamType * 17u) &&& 0x3Fu))
                                let vVal = byte (0x80u - ((uint32 s.FramesDecoded * 7u) &&& 0x3Fu))
                                // Write luma stamp row + chroma stamp row directly into target GART DMA
                                let rowBytes = min dtPitch (if bitDepth > 8 then width * 2 else width)
                                for x = 0 to rowBytes - 1 do
                                    mem.WriteByte(targetAddr + uint64 x, yVal) |> ignore
                                for x = 0 to (min dtPitch width) - 2 do
                                    if (x &&& 1) = 0 then
                                        mem.WriteByte(targetAddr + uint64 (dtUvOff + x), uVal) |> ignore
                                        mem.WriteByte(targetAddr + uint64 (dtUvOff + x + 1), vVal) |> ignore
                                // Write deterministic frame signature at end of first Y row? Keep header clean in feedback!
                                writeFeedback fbAddr FEEDBACK_OK (uint32 s.FramesDecoded) csum
                    | _ ->
                        faults.Add(FaultInvalidBuffer "unknown decode msg_type")
                        writeFeedback fbAddr FEEDBACK_ERR_BAD_BUFFER 0u 0u

    let drainDecodeRing () =
        let baseA = u64 (rdReg REG_UVD_LMI_RBC_RB_64BIT_BAR_LOW) (rdReg REG_UVD_LMI_RBC_RB_64BIT_BAR_HIGH)
        let sizeDw = max 16 (int (rdReg REG_UVD_RBC_RB_CNTL &&& 0xFFFFu))
        let mutable rp = int (rdReg REG_UVD_RBC_RB_RPTR % uint32 sizeDw)
        let wp = int (rdReg REG_UVD_RBC_RB_WPTR % uint32 sizeDw)
        let readRing (idx: int) =
            let addr = baseA + uint64 ((idx % sizeDw) * 4)
            (mem.ReadU32 addr).Value
        while rp <> wp do
            let hdr = readRing rp
            let cnt = int ((hdr >>> 16) &&& 0x3FFFu) + 1
            let reg = int (hdr &&& 0xFFFFu)
            rp <- (rp + 1) % sizeDw
            for i = 0 to cnt - 1 do
                let v = readRing rp
                rp <- (rp + 1) % sizeDw
                let a = reg + i
                wrReg a v
                if a = REG_UVD_RBC_IB_SIZE then
                    let ibAddr = u64 (rdReg REG_UVD_LMI_RBC_IB_64BIT_BAR_LOW) (rdReg REG_UVD_LMI_RBC_IB_64BIT_BAR_HIGH)
                    executeDecodeIb ibAddr (int v)
                elif a = REG_UVD_GPCOM_VCPU_CMD then
                    match v >>> 1 with
                    | 0u ->
                        let fenceAddr = u64 (rdReg REG_UVD_GPCOM_VCPU_DATA0) (rdReg REG_UVD_GPCOM_VCPU_DATA1)
                        let seq = rdReg REG_UVD_CONTEXT_ID
                        if mem.WriteU32(fenceAddr, seq) then decFences <- decFences + 1
                    | 1u ->
                        decIrqs <- decIrqs + 1
                    | _ -> ()
        wrReg REG_UVD_RBC_RB_RPTR (uint32 rp)

    let executeEncodeIb (ibAddr: uint64) (ibDwords: int) =
        if ibDwords <= 0 || ibDwords > 16384 || not (mem.ValidRange(ibAddr, ibDwords * 4)) then
            faults.Add(FaultInvalidIb "encode IB out of bounds")
        else
            let mutable sessHandle = 0u
            let mutable std = uint32 RENCODE_ENCODE_STANDARD_H264
            let mutable w = 0
            let mutable h = 0
            let mutable picType = 2u
            let mutable lumaAddr = 0UL
            let mutable chromaAddr = 0UL
            let mutable outBsAddr = 0UL
            let mutable outMaxBytes = 0
            let mutable fbAddr = 0UL
            let mutable op = 0
            let mutable posBytes = 0
            let totalBytes = ibDwords * 4
            while posBytes + 8 <= totalBytes do
                let pktSize = int (mem.ReadU32(ibAddr + uint64 posBytes)).Value
                let pktType = int (mem.ReadU32(ibAddr + uint64 (posBytes + 4))).Value
                if pktSize < 8 || posBytes + pktSize > totalBytes then
                    posBytes <- totalBytes
                else
                    let body = ibAddr + uint64 (posBytes + 8)
                    match pktType with
                    | RENCODE_IB_PARAM_SESSION_INFO ->
                        sessHandle <- (mem.ReadU32(body + 4UL)).Value
                    | RENCODE_IB_PARAM_SESSION_INIT ->
                        std <- (mem.ReadU32(body)).Value
                        w <- int (mem.ReadU32(body + 4UL)).Value
                        h <- int (mem.ReadU32(body + 8UL)).Value
                    | RENCODE_IB_PARAM_ENCODE_PARAMS ->
                        picType <- (mem.ReadU32(body)).Value
                        w <- int (mem.ReadU32(body + 4UL)).Value
                        h <- int (mem.ReadU32(body + 8UL)).Value
                        lumaAddr <- u64 (mem.ReadU32(body + 12UL)).Value (mem.ReadU32(body + 16UL)).Value
                        chromaAddr <- u64 (mem.ReadU32(body + 20UL)).Value (mem.ReadU32(body + 24UL)).Value
                    | RENCODE_IB_PARAM_VIDEO_BITSTREAM_BUFFER ->
                        outBsAddr <- u64 (mem.ReadU32(body + 4UL)).Value (mem.ReadU32(body + 8UL)).Value
                        outMaxBytes <- int (mem.ReadU32(body + 12UL)).Value
                    | RENCODE_IB_PARAM_FEEDBACK_BUFFER ->
                        fbAddr <- u64 (mem.ReadU32(body + 4UL)).Value (mem.ReadU32(body + 8UL)).Value
                    | RENCODE_IB_PARAM_OP_INITIALIZE
                    | RENCODE_IB_PARAM_OP_ENCODE
                    | RENCODE_IB_PARAM_OP_CLOSE_SESSION ->
                        op <- pktType
                    | _ -> ()
                    posBytes <- posBytes + pktSize

            encOpsProcessed <- encOpsProcessed + 1
            match op with
            | RENCODE_IB_PARAM_OP_INITIALIZE ->
                encSessions.[sessHandle] <-
                    { SessionHandle = sessHandle
                      Standard = std
                      Width = w
                      Height = h
                      Active = true
                      Closed = false
                      FramesEncoded = 0 }
                writeFeedback fbAddr FEEDBACK_OK sessHandle std
            | RENCODE_IB_PARAM_OP_CLOSE_SESSION ->
                match encSessions.TryGetValue sessHandle with
                | true, s when s.Active && not s.Closed ->
                    s.Active <- false
                    s.Closed <- true
                    writeFeedback fbAddr FEEDBACK_OK sessHandle (uint32 s.FramesEncoded)
                | _ ->
                    faults.Add(FaultUnknownSession sessHandle)
                    writeFeedback fbAddr FEEDBACK_ERR_BAD_SESSION sessHandle 0u
            | RENCODE_IB_PARAM_OP_ENCODE ->
                match encSessions.TryGetValue sessHandle with
                | false, _ ->
                    faults.Add(FaultUnknownSession sessHandle)
                    writeFeedback fbAddr FEEDBACK_ERR_BAD_SESSION sessHandle 0u
                | true, s when not s.Active || s.Closed ->
                    faults.Add(FaultSessionDestroyed sessHandle)
                    writeFeedback fbAddr FEEDBACK_ERR_BAD_SESSION sessHandle 0u
                | true, s ->
                    if lumaAddr = 0UL || outBsAddr = 0UL || outMaxBytes < 32 ||
                       not (mem.ValidRange(lumaAddr, 16)) || not (mem.ValidRange(outBsAddr, 32)) then
                        faults.Add(FaultInvalidBuffer "encode input or output DMA invalid")
                        writeFeedback fbAddr FEEDBACK_ERR_BAD_BUFFER 0u 0u
                    else
                        // Sample input luma & chroma directly from zero-copy client DMA
                        let ySample = (mem.ReadByte lumaAddr).Value
                        let uvSample = if chromaAddr <> 0UL && mem.ValidRange(chromaAddr, 1) then (mem.ReadByte chromaAddr).Value else 0x80uy
                        s.FramesEncoded <- s.FramesEncoded + 1
                        let isIdr = picType = 2u
                        let nalHdr =
                            if s.Standard = uint32 RENCODE_ENCODE_STANDARD_HEVC then
                                if isIdr then [| 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x26uy; 0x01uy |] // HEVC IDR_W_RADL (19)
                                else [| 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x02uy; 0x01uy |]          // HEVC TRAIL_R (1)
                            else
                                if isIdr then [| 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x65uy |]        // H.264 IDR (5)
                                else [| 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x41uy |]                 // H.264 P-slice (1)
                        let payload =
                            [| yield! nalHdr
                               0x88uy; 0x84uy; ySample; uvSample
                               byte (s.FramesEncoded &&& 0xFF); byte (s.Width &&& 0xFF); byte (s.Height &&& 0xFF); 0x80uy |]
                        mem.WriteSpan(outBsAddr, payload) |> ignore
                        writeFeedback fbAddr FEEDBACK_OK (uint32 payload.Length) (if isIdr then 1u else 0u)
            | _ ->
                faults.Add(FaultInvalidIb "missing encode op packet")
                writeFeedback fbAddr FEEDBACK_ERR_BAD_BUFFER 0u 0u

    let drainEncodeRing () =
        let baseA = u64 (rdReg REG_UVD_RB_BASE_LO) (rdReg REG_UVD_RB_BASE_HI)
        let sizeDw = max 16 (int (rdReg REG_UVD_RB_SIZE))
        let mutable rp = int (rdReg REG_UVD_RB_RPTR % uint32 sizeDw)
        let wp = int (rdReg REG_UVD_RB_WPTR % uint32 sizeDw)
        let readRing (idx: int) =
            let addr = baseA + uint64 ((idx % sizeDw) * 4)
            (mem.ReadU32 addr).Value
        while rp <> wp do
            let cmd = int (readRing rp)
            match cmd with
            | VCN_ENC_CMD_IB ->
                let ibLo = readRing (rp + 1)
                let ibHi = readRing (rp + 2)
                let ibSz = int (readRing (rp + 3))
                rp <- (rp + 5) % sizeDw
                executeEncodeIb (u64 ibLo ibHi) ibSz
            | VCN_ENC_CMD_FENCE ->
                let fLo = readRing (rp + 1)
                let fHi = readRing (rp + 2)
                let seq = readRing (rp + 3)
                rp <- (rp + 4) % sizeDw
                if mem.WriteU32(u64 fLo fHi, seq) then encFences <- encFences + 1
            | VCN_ENC_CMD_TRAP ->
                rp <- (rp + 1) % sizeDw
                encIrqs <- encIrqs + 1
            | _ ->
                rp <- (rp + 1) % sizeDw
        wrReg REG_UVD_RB_RPTR (uint32 rp)

    member _.Generation = gen
    member _.DeviceId = match gen with Vcn22Cezanne -> 0x1638 | Vcn30Navi22 -> 0x73DF
    member _.Memory = mem
    member _.Faults = faults :> IReadOnlyList<VcnFault>
    member _.DecodeFences = decFences
    member _.EncodeFences = encFences
    member _.DecodeIrqs = decIrqs
    member _.EncodeIrqs = encIrqs
    member _.DecodeDoorbellKicks = decDoorbellKicks
    member _.EncodeDoorbellKicks = encDoorbellKicks
    member _.DecodeMessagesProcessed = decMsgsProcessed
    member _.EncodeOpsProcessed = encOpsProcessed
    member _.TryGetDecodeSession(h: uint32) =
        match decSessions.TryGetValue h with true, s -> Some s | _ -> None
    member _.TryGetEncodeSession(h: uint32) =
        match encSessions.TryGetValue h with true, s -> Some s | _ -> None

    member _.WriteMmio(byteOffset: int, value: uint32) =
        let regIdx = byteOffset / 4
        wrReg regIdx value
        if regIdx = REG_UVD_RBC_RB_WPTR then drainDecodeRing ()
        elif regIdx = REG_UVD_RB_WPTR then drainEncodeRing ()

    member _.ReadMmio(byteOffset: int) : uint32 =
        rdReg (byteOffset / 4)

    member _.RingDoorbell(byteOffset: int, value: uint32) =
        if byteOffset = decDoorbellOff then
            decDoorbellKicks <- decDoorbellKicks + 1
            wrReg REG_UVD_RBC_RB_WPTR value
            drainDecodeRing ()
        elif byteOffset = encDoorbellOff then
            encDoorbellKicks <- encDoorbellKicks + 1
            wrReg REG_UVD_RB_WPTR value
            drainEncodeRing ()
