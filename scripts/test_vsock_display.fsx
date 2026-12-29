#load "../lib/wayland/wire.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../drivers/virtio/virtio_vsock.fs"
#load "../services/virtualization/vsock_display.fs"

open HvVsock
open VirtioVsock
open VsockDisplay

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %A, got %A)" name expected actual

let encodeFrameBytes (h: VsockHdr) (payload: byte[]) : byte[] =
    let buf = Array.zeroCreate<byte> (HvVsock.hdrSize + payload.Length)
    if not (HvVsock.encodeHdr h buf 0) then failwith "encodeHdr failed"
    for i = 0 to payload.Length - 1 do
        buf.[HvVsock.hdrSize + i] <- payload.[i]
    buf

let mkHostHdr
    (dstCid: uint64)
    (srcPort: uint32)
    (dstPort: uint32)
    (len: uint32)
    (op: int)
    (flags: uint32)
    (bufAlloc: uint32)
    (fwdCnt: uint32)
    : VsockHdr =
    { SrcCid = VSOCK_CID_HOST
      DstCid = dstCid
      SrcPort = srcPort
      DstPort = dstPort
      Len = len
      Type = uint16 VIRTIO_VSOCK_TYPE_STREAM
      Op = uint16 op
      Flags = flags
      BufAlloc = bufAlloc
      FwdCnt = fwdCnt }

// ============================================================================
// 1. RDS1 Header & Wire Layout
// ============================================================================

do
    let hdrBuf = Array.zeroCreate<byte> RDS_HDR_SIZE
    check "encodeHeader valid" (encodeHeader RDS_HELLO 16u 42u hdrBuf 0)
    // "RDS1" magic in little-endian bytes: 'R'(0x52) 'D'(0x44) 'S'(0x53) '1'(0x31)
    checkEq "magic b0" 0x52uy hdrBuf.[0]
    checkEq "magic b1" 0x44uy hdrBuf.[1]
    checkEq "magic b2" 0x53uy hdrBuf.[2]
    checkEq "magic b3" 0x31uy hdrBuf.[3]
    checkEq "msgType lo" 1uy hdrBuf.[4]
    checkEq "msgType hi" 0uy hdrBuf.[5]
    checkEq "flags lo" 0uy hdrBuf.[6]
    checkEq "flags hi" 0uy hdrBuf.[7]
    checkEq "len lo" 16uy hdrBuf.[8]
    checkEq "seq lo" 42uy hdrBuf.[12]

    match decodeHeader hdrBuf 0 with
    | Some h ->
        checkEq "hdr magic" RDS_MAGIC h.Magic
        checkEq "hdr type" RDS_HELLO h.MsgType
        checkEq "hdr flags" 0us h.Flags
        checkEq "hdr len" 16u h.PayloadLen
        checkEq "hdr seq" 42u h.Seq
    | None -> check "decodeHeader valid" false

    // Exact max payloadLen allowed; max + 1 rejected.
    check "encodeHeader max len ok" (encodeHeader RDS_FRAME RDS_MAX_PAYLOAD_LEN 1u hdrBuf 0)
    check "decodeHeader max len ok" (Option.isSome (decodeHeader hdrBuf 0))
    check "encodeHeader max+1 rejected" (not (encodeHeader RDS_FRAME (RDS_MAX_PAYLOAD_LEN + 1u) 1u hdrBuf 0))

    // Bad magic, non-zero flags, oversized payloadLen in raw bytes, short buffer.
    let badMagic = Array.copy hdrBuf
    badMagic.[0] <- 0x58uy
    check "decodeHeader bad magic rejected" (Option.isNone (decodeHeader badMagic 0))

    let badFlags = Array.copy hdrBuf
    badFlags.[6] <- 1uy
    check "decodeHeader nonzero flags rejected" (Option.isNone (decodeHeader badFlags 0))

    let tooBig = Array.copy hdrBuf
    let over = RDS_MAX_PAYLOAD_LEN + 1u
    tooBig.[8] <- byte (over &&& 0xFFu)
    tooBig.[9] <- byte ((over >>> 8) &&& 0xFFu)
    tooBig.[10] <- byte ((over >>> 16) &&& 0xFFu)
    tooBig.[11] <- byte ((over >>> 24) &&& 0xFFu)
    check "decodeHeader >32MiB rejected" (Option.isNone (decodeHeader tooBig 0))

    check "decodeHeader short buf rejected" (Option.isNone (decodeHeader (Array.zeroCreate<byte> 15) 0))
    check "decodeHeader negative off rejected" (Option.isNone (decodeHeader hdrBuf -1))

// ============================================================================
// 2. Guest -> Host round-trips (HELLO, FRAME, PING)
// ============================================================================

do
    match encodeHello 7u 1280u 800u RDS_FMT_BGRA8888 30u with
    | None -> check "encodeHello valid" false
    | Some pkt ->
        checkEq "HELLO size" 32 pkt.Length
        match decodeHeader pkt 0 with
        | None -> check "HELLO header" false
        | Some h ->
            match decodeGuestMsg h pkt RDS_HDR_SIZE with
            | Some (seq, RdsHello (w, ht, fmt, fps)) ->
                checkEq "HELLO seq" 7u seq
                checkEq "HELLO w" 1280u w
                checkEq "HELLO h" 800u ht
                checkEq "HELLO fmt" RDS_FMT_BGRA8888 fmt
                checkEq "HELLO fps" 30u fps
            | _ -> check "HELLO decode" false

    check "encodeHello 0 width rejected" (Option.isNone (encodeHello 1u 0u 100u RDS_FMT_BGRA8888 30u))
    check "encodeHello 0 height rejected" (Option.isNone (encodeHello 1u 100u 0u RDS_FMT_BGRA8888 30u))
    check "encodeHello bad format rejected" (Option.isNone (encodeHello 1u 100u 100u 2u 30u))
    check "encodeHello 0 fps rejected" (Option.isNone (encodeHello 1u 100u 100u RDS_FMT_BGRA8888 0u))

    // RDS_FRAME with stride > w * 4 (padded rows)
    let w = 4u
    let h = 3u
    let stride = 20u // 4 bytes padding per row
    let pixels = Array.init (int (h * stride)) (fun i -> byte ((i * 37 + 11) &&& 0xFF))
    let pts = 0x0102030405060708UL
    match encodeFrame 99u 10u 20u w h stride pts pixels with
    | None -> check "encodeFrame valid" false
    | Some pkt ->
        checkEq "FRAME total size" (16 + 28 + 60) pkt.Length
        match decodeHeader pkt 0 with
        | None -> check "FRAME header" false
        | Some hdr ->
            match decodeGuestMsg hdr pkt RDS_HDR_SIZE with
            | Some (seq, RdsFrame (x, y, rw, rh, rs, rpts, rpx)) ->
                checkEq "FRAME seq" 99u seq
                checkEq "FRAME x" 10u x
                checkEq "FRAME y" 20u y
                checkEq "FRAME w" w rw
                checkEq "FRAME h" h rh
                checkEq "FRAME stride" stride rs
                checkEq "FRAME pts" pts rpts
                checkEq "FRAME pixels" pixels rpx
            | _ -> check "FRAME decode" false

    // FRAME overflow & mismatch rejections
    check "encodeFrame stride < w*4 rejected"
        (Option.isNone (encodeFrame 1u 0u 0u 4u 2u 12u 0UL (Array.zeroCreate<byte> 24)))
    check "encodeFrame wrong pixels len rejected"
        (Option.isNone (encodeFrame 1u 0u 0u 4u 2u 16u 0UL (Array.zeroCreate<byte> 31)))
    check "encodeFramePrefix overflow rejected"
        (not (encodeFramePrefix 1u 0u 0u 16384u 65536u 65536u 0UL (Array.zeroCreate<byte> 44) 0))

    // Malformed FRAME payload with matching header len but h*stride != payloadLen-28
    let badFramePayload = Array.zeroCreate<byte> 32
    badFramePayload.[8] <- 1uy   // w = 1
    badFramePayload.[12] <- 1uy  // h = 1
    badFramePayload.[16] <- 4uy  // stride = 4 (Wait: 4 == 32-28; make h=2 so 8 != 4)
    badFramePayload.[12] <- 2uy
    let badFrameHdr = { Magic = RDS_MAGIC; MsgType = RDS_FRAME; Flags = 0us; PayloadLen = 32u; Seq = 1u }
    check "decodeGuestMsg FRAME size mismatch rejected" (Option.isNone (decodeGuestMsg badFrameHdr badFramePayload 0))

    // h*stride overflow wraparound (65536 * 65536 = 2^32 == 0 mod 2^32)
    let wrapFramePayload = Array.zeroCreate<byte> 28
    wrapFramePayload.[8] <- 1uy
    wrapFramePayload.[14] <- 1uy // h = 0x10000
    wrapFramePayload.[18] <- 1uy // stride = 0x10000
    let wrapFrameHdr = { Magic = RDS_MAGIC; MsgType = RDS_FRAME; Flags = 0us; PayloadLen = 28u; Seq = 1u }
    check "decodeGuestMsg FRAME u32 overflow rejected" (Option.isNone (decodeGuestMsg wrapFrameHdr wrapFramePayload 0))

    // RDS_PING round-trip
    let pingPkt = encodePing 123u 9876543210123UL
    checkEq "PING size" 24 pingPkt.Length
    match decodeHeader pingPkt 0 with
    | None -> check "PING header" false
    | Some hdr ->
        match decodeGuestMsg hdr pingPkt RDS_HDR_SIZE with
        | Some (seq, RdsPing rpts) ->
            checkEq "PING seq" 123u seq
            checkEq "PING pts" 9876543210123UL rpts
        | _ -> check "PING decode" false

// ============================================================================
// 3. Host -> Guest round-trips, rejections & input translation
// ============================================================================

do
    // ABS
    match encodeInputAbs 1u 16384u 32767u with
    | None -> check "encodeInputAbs valid" false
    | Some pkt ->
        checkEq "ABS roundtrip" (Some (1u, RdsInputAbs (16384u, 32767u))) (decodeHostPacket pkt 0 pkt.Length)
        let evs = translateHostInput (RdsInputAbs (16384u, 32767u))
        checkEq "ABS events len" 3 evs.Length
        checkEq "ABS x" { Kind = 4; Code = 0; Value = 16384 } evs.[0]
        checkEq "ABS y" { Kind = 4; Code = 1; Value = 32767 } evs.[1]
        checkEq "ABS syn" { Kind = 5; Code = 0; Value = 0 } evs.[2]

    check "encodeInputAbs x>32767 rejected" (Option.isNone (encodeInputAbs 1u 32768u 0u))
    check "encodeInputAbs y>32767 rejected" (Option.isNone (encodeInputAbs 1u 0u 32768u))
    let rawBadAbs = Array.zeroCreate<byte> 24
    encodeHeader RDS_INPUT_ABS 8u 1u rawBadAbs 0 |> ignore
    rawBadAbs.[17] <- 0x80uy // x = 32768
    check "decodeHostPacket ABS >32767 rejected" (Option.isNone (decodeHostPacket rawBadAbs 0 rawBadAbs.Length))

    // BTN
    for (btn, wantCode) in [ (RDS_BTN_LEFT, 0); (RDS_BTN_RIGHT, 1); (RDS_BTN_MIDDLE, 2) ] do
        match encodeInputBtn 2u btn 1u with
        | None -> check "encodeInputBtn valid" false
        | Some pkt ->
            checkEq "BTN roundtrip" (Some (2u, RdsInputBtn (btn, 1u))) (decodeHostPacket pkt 0 pkt.Length)
            let evs = translateHostInput (RdsInputBtn (btn, 1u))
            checkEq "BTN events len" 2 evs.Length
            checkEq "BTN event" { Kind = 3; Code = wantCode; Value = 1 } evs.[0]
            checkEq "BTN syn" { Kind = 5; Code = 0; Value = 0 } evs.[1]

    check "encodeInputBtn unknown rejected" (Option.isNone (encodeInputBtn 1u 0x113u 1u))
    check "encodeInputBtn pressed=2 rejected" (Option.isNone (encodeInputBtn 1u RDS_BTN_LEFT 2u))

    // KEY
    match encodeInputKey 3u 0x04u 1u with // HID 'A'
    | None -> check "encodeInputKey valid" false
    | Some pkt ->
        checkEq "KEY roundtrip" (Some (3u, RdsInputKey (0x04u, 1u))) (decodeHostPacket pkt 0 pkt.Length)
        let evs = translateHostInput (RdsInputKey (0x04u, 1u))
        checkEq "KEY events len" 2 evs.Length
        checkEq "KEY event" { Kind = 1; Code = 0x04; Value = 1 } evs.[0]
        checkEq "KEY syn" { Kind = 5; Code = 0; Value = 0 } evs.[1]

    check "encodeInputKey >0xFF rejected" (Option.isNone (encodeInputKey 1u 0x100u 1u))
    check "encodeInputKey pressed=2 rejected" (Option.isNone (encodeInputKey 1u 0x04u 2u))

    // SCROLL (signed negative + positive)
    let scr = encodeInputScroll 4u -3 5
    checkEq "SCROLL roundtrip" (Some (4u, RdsInputScroll (-3, 5))) (decodeHostPacket scr 0 scr.Length)
    let scrEvs = translateHostInput (RdsInputScroll (-3, 5))
    checkEq "SCROLL both len" 3 scrEvs.Length
    checkEq "SCROLL dx -> HWHEEL" { Kind = 2; Code = 6; Value = -3 } scrEvs.[0]
    checkEq "SCROLL dy -> WHEEL" { Kind = 2; Code = 8; Value = 5 } scrEvs.[1]
    checkEq "SCROLL syn" { Kind = 5; Code = 0; Value = 0 } scrEvs.[2]
    checkEq "SCROLL dx only" 2 (translateHostInput (RdsInputScroll (2, 0))).Length
    checkEq "SCROLL dy only" 2 (translateHostInput (RdsInputScroll (0, -1))).Length
    checkEq "SCROLL zero" 0 (translateHostInput (RdsInputScroll (0, 0))).Length

    // REQUEST_KEYFRAME
    let kf = encodeRequestKeyframe 5u
    checkEq "KF size" 16 kf.Length
    checkEq "KF roundtrip" (Some (5u, RdsRequestKeyframe)) (decodeHostPacket kf 0 kf.Length)
    checkEq "KF no input events" 0 (translateHostInput RdsRequestKeyframe).Length

    let badKf = Array.zeroCreate<byte> 17
    encodeHeader RDS_REQUEST_KEYFRAME 1u 5u badKf 0 |> ignore
    check "KF non-zero payload rejected" (Option.isNone (decodeHostPacket badKf 0 badKf.Length))

// ============================================================================
// 4. Incremental HostStreamDecoder (1-byte splits & coalesced messages)
// ============================================================================

do
    let m1 = (encodeInputAbs 10u 100u 200u).Value
    let m2 = encodeRequestKeyframe 11u
    let m3 = (encodeInputKey 12u 0x28u 0u).Value // Enter release
    let combined = Array.concat [| m1; m2; m3 |]

    let dec = createHostStreamDecoder ()
    let decoded = ResizeArray<uint32 * HostMsg>()
    let mutable ok = true
    let mutable i = 0
    while ok && i < combined.Length do
        match feedHostStream dec combined i 1 with
        | None -> ok <- false
        | Some (consumed, msgOpt) ->
            checkEq "1-byte consumed" 1 consumed
            i <- i + consumed
            match msgOpt with
            | Some m -> decoded.Add m
            | None -> ()
    check "1-byte stream ok" ok
    checkEq "1-byte stream count" 3 decoded.Count
    checkEq "stream m1" (10u, RdsInputAbs (100u, 200u)) decoded.[0]
    checkEq "stream m2" (11u, RdsRequestKeyframe) decoded.[1]
    checkEq "stream m3" (12u, RdsInputKey (0x28u, 0u)) decoded.[2]

    // Oversized host->guest header (> 64 bytes) fails closed immediately.
    let bigHdr = Array.zeroCreate<byte> RDS_HDR_SIZE
    encodeHeader RDS_INPUT_ABS 65u 1u bigHdr 0 |> ignore
    check "stream rejects host payload > 64B" (Option.isNone (feedHostStream dec bigHdr 0 bigHdr.Length))

// ============================================================================
// 5. fw_cfg opt/fsc/vsock-display parser
// ============================================================================

do
    let parseStr (s: string) =
        let bs = System.Text.Encoding.ASCII.GetBytes(s)
        parseConfig bs bs.Length

    checkEq "cfg empty" (Some (7000u, 30)) (parseStr "")
    checkEq "cfg newline" (Some (7000u, 30)) (parseStr "\n")
    checkEq "cfg port only" (Some (7001u, 30)) (parseStr "7001")
    checkEq "cfg port:fps" (Some (7001u, 60)) (parseStr "7001:60")
    checkEq "cfg :fps" (Some (7000u, 15)) (parseStr ":15")
    checkEq "cfg trailing crlf" (Some (8123u, 24)) (parseStr "8123:24\r\n")
    checkEq "cfg port 0 bad" None (parseStr "0")
    checkEq "cfg port 65536 bad" None (parseStr "65536")
    checkEq "cfg fps 0 bad" None (parseStr "7000:0")
    checkEq "cfg fps 61 bad" None (parseStr "7000:61")
    checkEq "cfg alpha bad" None (parseStr "abc")
    checkEq "cfg extra colon bad" None (parseStr "7000:30:9")

// ============================================================================
// 6. VirtioVsock Guest State Machine + Interop with HvVsock.VsockMux
// ============================================================================

do
    // Invalid CID fails closed.
    let badCid = createGuestStream 2UL 40000u 7000u
    check "guestBeginConnect rejects CID=2" (Option.isNone (guestBeginConnect badCid))

    // Full handshake + bidirectional data against HvVsock.VsockMux.
    let guestCid = 3UL
    let localPort = 40001u
    let hostPort = 7000u
    let gs = createGuestStream guestCid localPort hostPort
    let mux = HvVsock.createMux guestCid
    check "mux listen 7000" (HvVsock.listenPort mux hostPort)

    // Guest sends OP_REQUEST.
    let reqHdr = (guestBeginConnect gs).Value
    checkEq "gs Connecting" Connecting gs.State
    check "duplicate guestBeginConnect denied" (Option.isNone (guestBeginConnect gs))
    let sid = HvVsock.handleGuestPacket mux reqHdr [||] 0
    check "mux accepted OP_REQUEST" (sid >= 0)

    // Mux replies OP_RESPONSE -> Guest becomes Connected.
    let respPkt = (HvVsock.nextTxPacket mux).Value
    checkEq "mux sent OP_RESPONSE" (uint16 HvVsock.OP_RESPONSE) respPkt.Hdr.Op
    let respFrame = encodeFrameBytes respPkt.Hdr respPkt.Payload
    checkEq "gs accepts OP_RESPONSE" 1 (guestOnRxFrame gs respFrame 0 respFrame.Length)
    checkEq "gs Connected" Connected gs.State

    // Guest sends RDS_HELLO -> Mux receives exact bytes.
    let hello = (encodeHello 1u 800u 600u RDS_FMT_BGRA8888 30u).Value
    let rwHdr = (guestPrepareTxChunk gs hello.Length).Value
    checkEq "guest tx rw len" (uint32 hello.Length) rwHdr.Len
    checkEq "mux accepted guest OP_RW" sid (HvVsock.handleGuestPacket mux rwHdr hello 0)
    let muxRecvBuf = Array.zeroCreate<byte> 64
    let nRecv = HvVsock.hostRecv mux sid muxRecvBuf 0 64
    checkEq "mux recv len" hello.Length nRecv
    checkEq "mux recv bytes" hello (muxRecvBuf.[0..nRecv - 1])

    // Mux sends RDS_INPUT_ABS -> Guest receives exact bytes.
    let absPkt = (encodeInputAbs 1u 500u 600u).Value
    let nSent = HvVsock.hostSend mux sid absPkt 0 absPkt.Length
    checkEq "mux hostSend len" absPkt.Length nSent
    let h2gPkt = (HvVsock.nextTxPacket mux).Value
    let h2gFrame = encodeFrameBytes h2gPkt.Hdr h2gPkt.Payload
    checkEq "gs accepts OP_RW" 2 (guestOnRxFrame gs h2gFrame 0 h2gFrame.Length)
    let gRecvBuf = Array.zeroCreate<byte> 64
    let gRead = guestReadRx gs gRecvBuf 0 64
    checkEq "gs read len" absPkt.Length gRead
    checkEq "gs read bytes" absPkt (gRecvBuf.[0..gRead - 1])

    // Credit wraparound near 2^32.
    let nearWrap = 0xFFFFFFF0u
    seedGuestCredits gs nearWrap 100u 100u 64u (nearWrap - 32u)
    checkEq "wrap peer free" 32u (guestPeerFree gs)
    match guestPrepareTxChunk gs 100 with
    | None -> check "wrap prepare chunk" false
    | Some ch ->
        checkEq "wrap clamped len" 32u ch.Len
        checkEq "wrap TxCnt" (nearWrap + 32u) gs.TxCnt
    checkEq "wrap peer free now 0" 0u (guestPeerFree gs)
    check "wrap next chunk blocked" (Option.isNone (guestPrepareTxChunk gs 1))
    check "wrap NeedCreditRequest set" gs.NeedCreditRequest

    // Peer sends OP_CREDIT_UPDATE -> TX unblocks across 2^32 boundary.
    let cuHdr = mkHostHdr guestCid hostPort localPort 0u HvVsock.OP_CREDIT_UPDATE 0u 64u (nearWrap + 32u)
    checkEq "gs accepts credit update" 0 (guestOnRxPacket gs cuHdr [||] 0)
    checkEq "wrap peer free restored" 64u (guestPeerFree gs)

    // Peer sends OP_CREDIT_REQUEST -> return code 3.
    let crHdr = mkHostHdr guestCid hostPort localPort 0u HvVsock.OP_CREDIT_REQUEST 0u 64u (nearWrap + 32u)
    checkEq "gs credit request rc" 3 (guestOnRxPacket gs crHdr [||] 0)

    // Credit update threshold triggers after >= 1/4 RX buffer consumed.
    let rxChunk = Array.zeroCreate<byte> (GUEST_RX_BUF_BYTES / 4)
    let rxHdr = mkHostHdr guestCid hostPort localPort (uint32 rxChunk.Length) HvVsock.OP_RW 0u 64u (nearWrap + 32u)
    checkEq "gs rx 1/4 buf" 2 (guestOnRxPacket gs rxHdr rxChunk 0)
    let drain = Array.zeroCreate<byte> rxChunk.Length
    checkEq "gs read 1/4 buf" rxChunk.Length (guestReadRx gs drain 0 drain.Length)
    check "gs should send credit update" (guestShouldSendCreditUpdate gs)
    check "gs build credit update" (Option.isSome (guestBuildCreditUpdate gs))
    check "gs credit update cleared" (not (guestShouldSendCreditUpdate gs))

    // Mismatched CID/port rejected without closing valid stream.
    let badCidPkt = { cuHdr with DstCid = 99UL }
    checkEq "wrong dstCid rejected" -1 (guestOnRxPacket gs badCidPkt [||] 0)
    checkEq "stream still Connected after wrong CID" Connected gs.State

    let badPortPkt = { cuHdr with DstPort = 12345u }
    checkEq "wrong dstPort rejected" -1 (guestOnRxPacket gs badPortPkt [||] 0)
    checkEq "stream still Connected after wrong port" Connected gs.State

    // Control packet with non-zero payload fails closed.
    let badCtrl = mkHostHdr guestCid hostPort localPort 4u HvVsock.OP_CREDIT_UPDATE 0u 64u (nearWrap + 32u)
    checkEq "control with payload rejected" -1 (guestOnRxPacket gs badCtrl [| 1uy; 2uy; 3uy; 4uy |] 0)
    checkEq "stream closed on bad ctrl" Closed gs.State

    // RX window violation fails closed.
    let gs2 = createGuestStream guestCid 40002u hostPort
    guestBeginConnect gs2 |> ignore
    guestOnRxPacket gs2 (mkHostHdr guestCid hostPort 40002u 0u HvVsock.OP_RESPONSE 0u 65536u 0u) [||] 0 |> ignore
    seedGuestCredits gs2 0u 65530u 0u 65536u 0u // only 6 bytes free
    let overHdr = mkHostHdr guestCid hostPort 40002u 10u HvVsock.OP_RW 0u 65536u 0u
    checkEq "RX window violation rejected" -1 (guestOnRxPacket gs2 overHdr (Array.zeroCreate<byte> 10) 0)
    checkEq "stream closed on RX overflow" Closed gs2.State

    // OP_RST sets ResetSeen & Closed.
    let gs3 = createGuestStream guestCid 40003u hostPort
    guestBeginConnect gs3 |> ignore
    guestOnRxPacket gs3 (mkHostHdr guestCid hostPort 40003u 0u HvVsock.OP_RESPONSE 0u 65536u 0u) [||] 0 |> ignore
    checkEq "OP_RST rc" 4 (guestOnRxPacket gs3 (mkHostHdr guestCid hostPort 40003u 0u HvVsock.OP_RST 0u 0u 0u) [||] 0)
    checkEq "OP_RST closed" Closed gs3.State
    check "OP_RST ResetSeen" gs3.ResetSeen

printfn "test_vsock_display: %d passed, %d failed" passed failed
if failed > 0 then exit 1
