/// Executable Linux-oracle verification suite for AMD VCN 2.2 (Cezanne 1002:1638)
/// and VCN 3.0 (Navi 22 1002:73DF) decode + encode engines.
module AmdVcn.Tests.Program

open System
open AmdVcn.VcnOracle

let mutable private passed = 0
let mutable private failed = 0

let private check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let private pkt0 (reg: int) (cnt: int) : uint32 =
    (uint32 (cnt - 1) <<< 16) ||| (uint32 reg &&& 0xFFFFu)

let private writeCreateMsg (mem: VcnMemory) (addr: uint64) (sess: uint32) (streamType: uint32) (w: int) (h: int) =
    mem.WriteU32(addr + 0UL, 128u) |> ignore
    mem.WriteU32(addr + 4UL, uint32 RDECODE_IB_PARAM_MSG_HEADER) |> ignore
    mem.WriteU32(addr + 8UL, uint32 RDECODE_MSG_CREATE) |> ignore
    mem.WriteU32(addr + 12UL, sess) |> ignore
    mem.WriteU32(addr + 16UL, 1u) |> ignore
    mem.WriteU32(addr + 64UL, streamType) |> ignore
    mem.WriteU32(addr + 68UL, 0u) |> ignore
    mem.WriteU32(addr + 72UL, uint32 w) |> ignore
    mem.WriteU32(addr + 76UL, uint32 h) |> ignore

let private writeDecodeMsg (mem: VcnMemory) (addr: uint64) (sess: uint32) (streamType: uint32) (w: int) (h: int) (bsdLen: int) (pitch: int) (uvOff: int) (bitDepth: int) =
    mem.WriteU32(addr + 0UL, 256u) |> ignore
    mem.WriteU32(addr + 4UL, uint32 RDECODE_IB_PARAM_MSG_HEADER) |> ignore
    mem.WriteU32(addr + 8UL, uint32 RDECODE_MSG_DECODE) |> ignore
    mem.WriteU32(addr + 12UL, sess) |> ignore
    mem.WriteU32(addr + 16UL, 2u) |> ignore
    mem.WriteU32(addr + 64UL, streamType) |> ignore
    mem.WriteU32(addr + 68UL, 1u) |> ignore
    mem.WriteU32(addr + 72UL, uint32 w) |> ignore
    mem.WriteU32(addr + 76UL, uint32 h) |> ignore
    mem.WriteU32(addr + 80UL, uint32 bsdLen) |> ignore
    mem.WriteU32(addr + 84UL, 65536u) |> ignore
    mem.WriteU32(addr + 88UL, uint32 (uvOff + pitch * (h / 2))) |> ignore
    mem.WriteU32(addr + 92UL, uint32 pitch) |> ignore
    mem.WriteU32(addr + 96UL, uint32 uvOff) |> ignore
    mem.WriteU32(addr + 112UL, uint32 bitDepth) |> ignore

let private writeDestroyMsg (mem: VcnMemory) (addr: uint64) (sess: uint32) =
    mem.WriteU32(addr + 0UL, 64u) |> ignore
    mem.WriteU32(addr + 4UL, uint32 RDECODE_IB_PARAM_MSG_HEADER) |> ignore
    mem.WriteU32(addr + 8UL, uint32 RDECODE_MSG_DESTROY) |> ignore
    mem.WriteU32(addr + 12UL, sess) |> ignore

let private writeDecodeIb (mem: VcnMemory) (ibAddr: uint64) (msgAddr: uint64) (bsAddr: uint64) (dpbAddr: uint64) (targetAddr: uint64) (fbAddr: uint64) (withData: bool) : int =
    let mutable dw = 0
    let emitParam (paramType: int) (a: uint64) =
        mem.WriteU32(ibAddr + uint64 (dw * 4), pkt0 REG_UVD_GPCOM_VCPU_DATA0 2) |> ignore
        mem.WriteU32(ibAddr + uint64 ((dw + 1) * 4), uint32 a) |> ignore
        mem.WriteU32(ibAddr + uint64 ((dw + 2) * 4), uint32 (a >>> 32)) |> ignore
        mem.WriteU32(ibAddr + uint64 ((dw + 3) * 4), pkt0 REG_UVD_GPCOM_VCPU_CMD 1) |> ignore
        mem.WriteU32(ibAddr + uint64 ((dw + 4) * 4), uint32 (paramType <<< 1)) |> ignore
        dw <- dw + 5
    emitParam RDECODE_IB_PARAM_MSG_BUFFER msgAddr
    if withData then
        emitParam RDECODE_IB_PARAM_BITSTREAM_BUFFER bsAddr
        emitParam RDECODE_IB_PARAM_DPB_BUFFER dpbAddr
        emitParam RDECODE_IB_PARAM_DECODE_TARGET_BUFFER targetAddr
        emitParam RDECODE_IB_PARAM_FEEDBACK_BUFFER fbAddr
    else
        emitParam RDECODE_IB_PARAM_FEEDBACK_BUFFER fbAddr
    dw

let private submitDecodeRing (dev: VcnOracleDevice) (ringBase: uint64) (ringDw: int) (wptr: byref<int>) (ibAddr: uint64) (ibDw: int) (fenceAddr: uint64) (seq: uint32) (useDoorbell: bool) =
    let mutable w = wptr
    let emit v =
        dev.Memory.WriteU32(ringBase + uint64 ((w % ringDw) * 4), v) |> ignore
        w <- (w + 1) % ringDw
    emit (pkt0 REG_UVD_LMI_RBC_IB_64BIT_BAR_LOW 4)
    emit (uint32 ibAddr)
    emit (uint32 (ibAddr >>> 32))
    emit (uint32 ibDw)
    emit 0u
    emit (pkt0 REG_UVD_CONTEXT_ID 1)
    emit seq
    emit (pkt0 REG_UVD_GPCOM_VCPU_DATA0 2)
    emit (uint32 fenceAddr)
    emit (uint32 (fenceAddr >>> 32))
    emit (pkt0 REG_UVD_GPCOM_VCPU_CMD 1)
    emit (uint32 (VCN_DEC_CMD_FENCE <<< 1))
    emit (pkt0 REG_UVD_GPCOM_VCPU_CMD 1)
    emit (uint32 (VCN_DEC_CMD_TRAP <<< 1))
    wptr <- w
    if useDoorbell then
        let db = if dev.DeviceId = 0x1638 then VCN22_DOORBELL_DEC else VCN30_DOORBELL_DEC
        dev.RingDoorbell(db, uint32 w)
    else
        dev.WriteMmio(REG_UVD_RBC_RB_WPTR * 4, uint32 w)

let private writeEncodeIb (mem: VcnMemory) (ibAddr: uint64) (sess: uint32) (std: uint32) (op: int) (w: int) (h: int) (isIdr: bool) (lumaAddr: uint64) (chromaAddr: uint64) (outBsAddr: uint64) (fbAddr: uint64) : int =
    let mutable dw = 0
    let beginPkt (pktType: int) (bodyDw: int) =
        mem.WriteU32(ibAddr + uint64 (dw * 4), uint32 ((bodyDw + 2) * 4)) |> ignore
        mem.WriteU32(ibAddr + uint64 ((dw + 1) * 4), uint32 pktType) |> ignore
        let b = dw + 2
        dw <- dw + bodyDw + 2
        b
    let s0 = beginPkt RENCODE_IB_PARAM_SESSION_INFO 4
    mem.WriteU32(ibAddr + uint64 (s0 * 4), 0x00010000u) |> ignore
    mem.WriteU32(ibAddr + uint64 ((s0 + 1) * 4), sess) |> ignore
    let s1 = beginPkt RENCODE_IB_PARAM_TASK_INFO 3
    mem.WriteU32(ibAddr + uint64 ((s1 + 1) * 4), 1u) |> ignore
    mem.WriteU32(ibAddr + uint64 ((s1 + 2) * 4), 1u) |> ignore
    if op = RENCODE_IB_PARAM_OP_INITIALIZE then
        let s2 = beginPkt RENCODE_IB_PARAM_SESSION_INIT 6
        mem.WriteU32(ibAddr + uint64 (s2 * 4), std) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s2 + 1) * 4), uint32 w) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s2 + 2) * 4), uint32 h) |> ignore
        let s3 = beginPkt RENCODE_IB_PARAM_FEEDBACK_BUFFER 4
        mem.WriteU32(ibAddr + uint64 ((s3 + 1) * 4), uint32 fbAddr) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s3 + 2) * 4), uint32 (fbAddr >>> 32)) |> ignore
        let _ = beginPkt RENCODE_IB_PARAM_OP_INITIALIZE 0
        ()
    elif op = RENCODE_IB_PARAM_OP_ENCODE then
        let s2 = beginPkt RENCODE_IB_PARAM_ENCODE_PARAMS 9
        mem.WriteU32(ibAddr + uint64 (s2 * 4), if isIdr then 2u else 0u) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s2 + 1) * 4), uint32 w) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s2 + 2) * 4), uint32 h) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s2 + 3) * 4), uint32 lumaAddr) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s2 + 4) * 4), uint32 (lumaAddr >>> 32)) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s2 + 5) * 4), uint32 chromaAddr) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s2 + 6) * 4), uint32 (chromaAddr >>> 32)) |> ignore
        let s3 = beginPkt RENCODE_IB_PARAM_VIDEO_BITSTREAM_BUFFER 4
        mem.WriteU32(ibAddr + uint64 ((s3 + 1) * 4), uint32 outBsAddr) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s3 + 2) * 4), uint32 (outBsAddr >>> 32)) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s3 + 3) * 4), 65536u) |> ignore
        let s4 = beginPkt RENCODE_IB_PARAM_FEEDBACK_BUFFER 4
        mem.WriteU32(ibAddr + uint64 ((s4 + 1) * 4), uint32 fbAddr) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s4 + 2) * 4), uint32 (fbAddr >>> 32)) |> ignore
        let _ = beginPkt RENCODE_IB_PARAM_OP_ENCODE 0
        ()
    else
        let s3 = beginPkt RENCODE_IB_PARAM_FEEDBACK_BUFFER 4
        mem.WriteU32(ibAddr + uint64 ((s3 + 1) * 4), uint32 fbAddr) |> ignore
        mem.WriteU32(ibAddr + uint64 ((s3 + 2) * 4), uint32 (fbAddr >>> 32)) |> ignore
        let _ = beginPkt RENCODE_IB_PARAM_OP_CLOSE_SESSION 0
        ()
    mem.WriteU32(ibAddr + uint64 (s1 * 4), uint32 (dw * 4)) |> ignore
    dw

let private submitEncodeRing (dev: VcnOracleDevice) (ringBase: uint64) (ringDw: int) (wptr: byref<int>) (ibAddr: uint64) (ibDw: int) (fenceAddr: uint64) (seq: uint32) =
    let mutable w = wptr
    let emit v =
        dev.Memory.WriteU32(ringBase + uint64 ((w % ringDw) * 4), v) |> ignore
        w <- (w + 1) % ringDw
    emit (uint32 VCN_ENC_CMD_IB)
    emit (uint32 ibAddr)
    emit (uint32 (ibAddr >>> 32))
    emit (uint32 ibDw)
    emit 0u
    emit (uint32 VCN_ENC_CMD_FENCE)
    emit (uint32 fenceAddr)
    emit (uint32 (fenceAddr >>> 32))
    emit seq
    emit (uint32 VCN_ENC_CMD_TRAP)
    wptr <- w
    let db = if dev.DeviceId = 0x1638 then VCN22_DOORBELL_ENC0 else VCN30_DOORBELL_ENC0
    dev.RingDoorbell(db, uint32 w)

let private runGenerationSuite (label: string) (gen: VcnGeneration) (expectAv1: bool) =
    let mem = VcnMemory(20 * 1024 * 1024)
    let dev = VcnOracleDevice(gen, mem)
    let decRingBase = 0x10000UL
    let decRingDw = 64 // intentionally small to prove ring wraparound!
    let encRingBase = 0x20000UL
    let encRingDw = 64
    let ibAddr = 0x30000UL
    let msgAddr = 0x34000UL
    let bsAddr = 0x40000UL
    let dpbAddr = 0x50000UL
    let targetAddr = 0x200000UL
    let fbAddr = 0x38000UL
    let fenceAddr = 0x39000UL
    let encLumaAddr = 0xC0000UL
    let encChromaAddr = 0xD0000UL
    let encOutAddr = 0xE0000UL

    // Program decode & encode ring registers
    dev.WriteMmio(REG_UVD_LMI_RBC_RB_64BIT_BAR_LOW * 4, uint32 decRingBase)
    dev.WriteMmio(REG_UVD_LMI_RBC_RB_64BIT_BAR_HIGH * 4, uint32 (decRingBase >>> 32))
    dev.WriteMmio(REG_UVD_RBC_RB_CNTL * 4, uint32 decRingDw)
    dev.WriteMmio(REG_UVD_RB_BASE_LO * 4, uint32 encRingBase)
    dev.WriteMmio(REG_UVD_RB_BASE_HI * 4, uint32 (encRingBase >>> 32))
    dev.WriteMmio(REG_UVD_RB_SIZE * 4, uint32 encRingDw)

    let mutable decWptr = 0
    let mutable encWptr = 0
    let mutable decSeq = 1u
    let mutable encSeq = 1u

    // 1. Decode H.264, HEVC, VP9 across ring wraparound
    for (codecName, streamType, sessId, bitDepth) in
        [ ("H264", uint32 RDECODE_CODEC_H264_PERF, 101u, 8)
          ("HEVC", uint32 RDECODE_CODEC_HEVC, 102u, 10)
          ("VP9", uint32 RDECODE_CODEC_VP9, 103u, 8) ] do
        writeCreateMsg mem msgAddr sessId streamType 1920 1080
        let ibDw = writeDecodeIb mem ibAddr msgAddr bsAddr dpbAddr targetAddr fbAddr false
        submitDecodeRing dev decRingBase decRingDw &decWptr ibAddr ibDw fenceAddr decSeq true
        check $"{label} {codecName} create fence" (mem.ReadU32(fenceAddr) = Some decSeq)
        check $"{label} {codecName} create feedback OK" (mem.ReadU32(fbAddr) = Some FEEDBACK_OK)
        decSeq <- decSeq + 1u

        // Write synthetic bitstream directly into zero-copy bsAddr
        mem.WriteSpan(bsAddr, [| 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x67uy; 0x42uy; 0x00uy; 0x28uy; byte sessId |]) |> ignore
        mem.WriteByte(targetAddr, 0uy) |> ignore
        writeDecodeMsg mem msgAddr sessId streamType 1920 1080 9 1920 (1920 * 1088) bitDepth
        let ibDw2 = writeDecodeIb mem ibAddr msgAddr bsAddr dpbAddr targetAddr fbAddr true
        submitDecodeRing dev decRingBase decRingDw &decWptr ibAddr ibDw2 fenceAddr decSeq true
        check $"{label} {codecName} decode fence" (mem.ReadU32(fenceAddr) = Some decSeq)
        check $"{label} {codecName} decode feedback OK" (mem.ReadU32(fbAddr) = Some FEEDBACK_OK)
        check $"{label} {codecName} zero-copy target Y written" ((mem.ReadByte targetAddr).Value <> 0uy)
        check $"{label} {codecName} zero-copy target UV written" ((mem.ReadByte (targetAddr + uint64 (1920 * 1088))).Value <> 0uy)
        match dev.TryGetDecodeSession sessId with
        | Some s ->
            check $"{label} {codecName} DPB ownership bound" (s.BoundDpbAddr = dpbAddr && s.FramesDecoded = 1)
        | None -> check $"{label} {codecName} session exists" false
        decSeq <- decSeq + 1u

        writeDestroyMsg mem msgAddr sessId
        let ibDw3 = writeDecodeIb mem ibAddr msgAddr bsAddr dpbAddr targetAddr fbAddr false
        submitDecodeRing dev decRingBase decRingDw &decWptr ibAddr ibDw3 fenceAddr decSeq true
        check $"{label} {codecName} destroy fence" (mem.ReadU32(fenceAddr) = Some decSeq)
        decSeq <- decSeq + 1u

        // Post-destroy decode MUST fail closed!
        let faultsBefore = dev.Faults.Count
        writeDecodeMsg mem msgAddr sessId streamType 1920 1080 9 1920 (1920 * 1088) bitDepth
        let ibDw4 = writeDecodeIb mem ibAddr msgAddr bsAddr dpbAddr targetAddr fbAddr true
        submitDecodeRing dev decRingBase decRingDw &decWptr ibAddr ibDw4 fenceAddr decSeq true
        check $"{label} {codecName} post-destroy rejected" (dev.Faults.Count = faultsBefore + 1 && mem.ReadU32(fbAddr) = Some FEEDBACK_ERR_BAD_SESSION)
        decSeq <- decSeq + 1u

    // 2. AV1 generation gate: rejected on VCN 2.2 Cezanne, accepted on VCN 3.0 Navi 22!
    let av1Sess = 200u
    let faultsBeforeAv1 = dev.Faults.Count
    writeCreateMsg mem msgAddr av1Sess (uint32 RDECODE_CODEC_AV1) 3840 2160
    let ibAv1 = writeDecodeIb mem ibAddr msgAddr bsAddr dpbAddr targetAddr fbAddr false
    submitDecodeRing dev decRingBase decRingDw &decWptr ibAddr ibAv1 fenceAddr decSeq true
    decSeq <- decSeq + 1u
    if expectAv1 then
        check $"{label} AV1 create accepted on VCN 3.0" (dev.Faults.Count = faultsBeforeAv1 && mem.ReadU32(fbAddr) = Some FEEDBACK_OK)
        mem.WriteSpan(bsAddr, [| 0x0Auy; 0x04uy; 0x00uy; 0x00uy; 0x32uy; 0x02uy; 0x10uy; 0x00uy |]) |> ignore
        writeDecodeMsg mem msgAddr av1Sess (uint32 RDECODE_CODEC_AV1) 3840 2160 8 3840 (3840 * 2176) 10
        let ibAv1Dec = writeDecodeIb mem ibAddr msgAddr bsAddr dpbAddr targetAddr fbAddr true
        submitDecodeRing dev decRingBase decRingDw &decWptr ibAddr ibAv1Dec fenceAddr decSeq true
        check $"{label} AV1 decode P010 zero-copy OK" (mem.ReadU32(fbAddr) = Some FEEDBACK_OK && (mem.ReadByte targetAddr).Value <> 0uy)
        decSeq <- decSeq + 1u
    else
        check $"{label} AV1 rejected fail-closed on VCN 2.2" (dev.Faults.Count = faultsBeforeAv1 + 1 && mem.ReadU32(fbAddr) = Some FEEDBACK_ERR_UNSUPPORTED)

    // 3. Encode H.264 & HEVC (OP_INITIALIZE -> OP_ENCODE IDR & P -> OP_CLOSE_SESSION)
    mem.WriteSpan(encLumaAddr, [| 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy; 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy; 0x66uy; 0x77uy; 0x88uy; 0x99uy; 0xAAuy; 0xBBuy; 0xCCuy |]) |> ignore
    mem.WriteSpan(encChromaAddr, [| 0x80uy; 0x90uy; 0x70uy; 0x80uy |]) |> ignore
    for (encName, std, sessId, expectNalByte) in
        [ ("H264", uint32 RENCODE_ENCODE_STANDARD_H264, 301u, 0x65uy)
          ("HEVC", uint32 RENCODE_ENCODE_STANDARD_HEVC, 302u, 0x26uy) ] do
        let ibInit = writeEncodeIb mem ibAddr sessId std RENCODE_IB_PARAM_OP_INITIALIZE 1280 720 true encLumaAddr encChromaAddr encOutAddr fbAddr
        submitEncodeRing dev encRingBase encRingDw &encWptr ibAddr ibInit fenceAddr encSeq
        check $"{label} {encName} enc init fence+OK" (mem.ReadU32(fenceAddr) = Some encSeq && mem.ReadU32(fbAddr) = Some FEEDBACK_OK)
        encSeq <- encSeq + 1u

        let ibEnc0 = writeEncodeIb mem ibAddr sessId std RENCODE_IB_PARAM_OP_ENCODE 1280 720 true encLumaAddr encChromaAddr encOutAddr fbAddr
        submitEncodeRing dev encRingBase encRingDw &encWptr ibAddr ibEnc0 fenceAddr encSeq
        let outLen = (mem.ReadU32(fbAddr + 4UL)).Value
        check $"{label} {encName} enc IDR fence+len" (mem.ReadU32(fenceAddr) = Some encSeq && outLen >= 12u)
        check $"{label} {encName} enc IDR Annex-B NAL" ((mem.ReadByte(encOutAddr + 4UL)).Value = expectNalByte)
        encSeq <- encSeq + 1u

        let ibEnc1 = writeEncodeIb mem ibAddr sessId std RENCODE_IB_PARAM_OP_ENCODE 1280 720 false encLumaAddr encChromaAddr encOutAddr fbAddr
        submitEncodeRing dev encRingBase encRingDw &encWptr ibAddr ibEnc1 fenceAddr encSeq
        check $"{label} {encName} enc P-frame OK" (mem.ReadU32(fenceAddr) = Some encSeq && mem.ReadU32(fbAddr) = Some FEEDBACK_OK)
        encSeq <- encSeq + 1u

        let ibClose = writeEncodeIb mem ibAddr sessId std RENCODE_IB_PARAM_OP_CLOSE_SESSION 1280 720 false encLumaAddr encChromaAddr encOutAddr fbAddr
        submitEncodeRing dev encRingBase encRingDw &encWptr ibAddr ibClose fenceAddr encSeq
        check $"{label} {encName} enc close OK" (mem.ReadU32(fenceAddr) = Some encSeq && mem.ReadU32(fbAddr) = Some FEEDBACK_OK)
        encSeq <- encSeq + 1u

        // Post-close encode MUST fail closed!
        let fbBefore = dev.Faults.Count
        let ibLate = writeEncodeIb mem ibAddr sessId std RENCODE_IB_PARAM_OP_ENCODE 1280 720 false encLumaAddr encChromaAddr encOutAddr fbAddr
        submitEncodeRing dev encRingBase encRingDw &encWptr ibAddr ibLate fenceAddr encSeq
        check $"{label} {encName} post-close enc rejected" (dev.Faults.Count = fbBefore + 1 && mem.ReadU32(fbAddr) = Some FEEDBACK_ERR_BAD_SESSION)
        encSeq <- encSeq + 1u

    check $"{label} decode doorbells & IRQs match fences" (dev.DecodeDoorbellKicks = dev.DecodeFences && dev.DecodeIrqs = dev.DecodeFences)
    check $"{label} encode doorbells & IRQs match fences" (dev.EncodeDoorbellKicks = dev.EncodeFences && dev.EncodeIrqs = dev.EncodeFences)

[<EntryPoint>]
let main _ =
    runGenerationSuite "VCN2.2-Cezanne(1002:1638)" Vcn22Cezanne false
    runGenerationSuite "VCN3.0-Navi22(1002:73DF)" Vcn30Navi22 true
    printfn "=== AMD VCN 2.2/3.0 ORACLE TEST SUMMARY: %d passed, %d failed ===" passed failed
    if failed = 0 then 0 else 1
