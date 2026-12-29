#load "../lib/wayland/wire.fs"
#load "../services/virtualization/hv_vsock.fs"

open HvVsock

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

let mkGuestHdr
    (srcCid: uint64)
    (srcPort: uint32)
    (dstPort: uint32)
    (len: uint32)
    (op: int)
    (flags: uint32)
    (bufAlloc: uint32)
    (fwdCnt: uint32)
    : VsockHdr =
    { SrcCid = srcCid
      DstCid = VSOCK_CID_HOST
      SrcPort = srcPort
      DstPort = dstPort
      Len = len
      Type = uint16 VIRTIO_VSOCK_TYPE_STREAM
      Op = uint16 op
      Flags = flags
      BufAlloc = bufAlloc
      FwdCnt = fwdCnt }

let mkFrame (h: VsockHdr) (payload: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> (hdrSize + payload.Length)
    let ok = encodeHdr h out 0
    if not ok then
        failwith "mkFrame: encodeHdr failed"
    for i = 0 to payload.Length - 1 do
        out.[hdrSize + i] <- payload.[i]
    out

let drainAllTx (mux: VsockMux) : VsockPacket list =
    let rec loop acc =
        match nextTxPacket mux with
        | None -> List.rev acc
        | Some p -> loop (p :: acc)
    loop []

let patternBytes (len: int) (seed: int) : byte[] =
    Array.init len (fun i -> byte ((i * 37 + seed) &&& 0xFF))

// ============================================================================
// 1. Constants & guest_cid config layout (VIO_CFG + 0)
// ============================================================================

checkEq "VIRTIO_ID_VSOCK" 19 VIRTIO_ID_VSOCK
checkEq "VIRTIO_VSOCK_TYPE_STREAM" 1 VIRTIO_VSOCK_TYPE_STREAM
checkEq "OP_INVALID" 0 OP_INVALID
checkEq "OP_REQUEST" 1 OP_REQUEST
checkEq "OP_RESPONSE" 2 OP_RESPONSE
checkEq "OP_RST" 3 OP_RST
checkEq "OP_SHUTDOWN" 4 OP_SHUTDOWN
checkEq "OP_RW" 5 OP_RW
checkEq "OP_CREDIT_UPDATE" 6 OP_CREDIT_UPDATE
checkEq "OP_CREDIT_REQUEST" 7 OP_CREDIT_REQUEST
checkEq "SHUTDOWN_RCV" 1 SHUTDOWN_RCV
checkEq "SHUTDOWN_SEND" 2 SHUTDOWN_SEND
checkEq "VSOCK_CID_HOST" 2UL VSOCK_CID_HOST
checkEq "hdrSize" 44 hdrSize
checkEq "maxPayloadBytes" 65536 maxPayloadBytes
checkEq "maxStreams" 32 maxStreams
checkEq "streamBufBytes" 65536 streamBufBytes

let cfg3 = encodeGuestCidConfig 3UL
checkEq "guest_cid len" 8 cfg3.Length
checkEq "guest_cid=3 LE" [| 3uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |] cfg3

let cfgBig = encodeGuestCidConfig 0xF1E2D3C4B5A69788UL
checkEq
    "guest_cid big LE"
    [| 0x88uy; 0x97uy; 0xA6uy; 0xB5uy; 0xC4uy; 0xD3uy; 0xE2uy; 0xF1uy |]
    cfgBig

// ============================================================================
// 2. 44-byte header encode/decode round-trip & endianness
// ============================================================================

let sampleHdr =
    { SrcCid = 0xF001020380050607UL
      DstCid = 0x80000000DEADBEEFUL
      SrcPort = 0x9ABCDEF0u
      DstPort = 0x13579BDFu
      Len = 65536u
      Type = uint16 VIRTIO_VSOCK_TYPE_STREAM
      Op = uint16 OP_RW
      Flags = 0xA55A0003u
      BufAlloc = 0x80010000u
      FwdCnt = 0xFFFFFFF0u }

let hdrBuf = Array.zeroCreate<byte> (hdrSize + 12)
check "encodeHdr at off 0" (encodeHdr sampleHdr hdrBuf 0)
checkEq "decodeHdr round-trip off 0" (Some sampleHdr) (decodeHdr hdrBuf 0)

// Spot-check raw LE wire layout for key fields
checkEq "wire src_cid[0]" 0x07uy hdrBuf.[0]
checkEq "wire src_cid[7]" 0xF0uy hdrBuf.[7]
checkEq "wire dst_cid[0]" 0xEFuy hdrBuf.[8]
checkEq "wire dst_cid[7]" 0x80uy hdrBuf.[15]
checkEq "wire src_port[0]" 0xF0uy hdrBuf.[16]
checkEq "wire src_port[3]" 0x9Auy hdrBuf.[19]
checkEq "wire dst_port[0]" 0xDFuy hdrBuf.[20]
checkEq "wire dst_port[3]" 0x13uy hdrBuf.[23]
checkEq "wire len[0]" 0x00uy hdrBuf.[24]
checkEq "wire len[2]" 0x01uy hdrBuf.[26]
checkEq "wire type LE" 0x01uy hdrBuf.[28]
checkEq "wire type hi" 0x00uy hdrBuf.[29]
checkEq "wire op LE" 0x05uy hdrBuf.[30]
checkEq "wire op hi" 0x00uy hdrBuf.[31]
checkEq "wire flags[3]" 0xA5uy hdrBuf.[35]
checkEq "wire buf_alloc[3]" 0x80uy hdrBuf.[39]
checkEq "wire fwd_cnt[0]" 0xF0uy hdrBuf.[40]
checkEq "wire fwd_cnt[3]" 0xFFuy hdrBuf.[43]

let hdrBufOff = Array.zeroCreate<byte> (hdrSize + 12)
check "encodeHdr at off 12" (encodeHdr sampleHdr hdrBufOff 12)
checkEq "decodeHdr round-trip off 12" (Some sampleHdr) (decodeHdr hdrBufOff 12)

// ============================================================================
// 3. Malformed, truncated, oversized, unknown-type & unknown-op rejection
// ============================================================================

check "decodeHdr empty" (decodeHdr [||] 0 |> Option.isNone)
check "decodeHdr 43B truncated" (decodeHdr (Array.zeroCreate<byte> 43) 0 |> Option.isNone)
check "decodeHdr neg off" (decodeHdr hdrBuf -1 |> Option.isNone)
check "decodeHdr off past end" (decodeHdr hdrBuf 13 |> Option.isNone)
check "decodeHdr huge off (no int overflow)" (decodeHdr hdrBuf System.Int32.MaxValue |> Option.isNone)

check "encodeHdr 43B truncated" (not (encodeHdr sampleHdr (Array.zeroCreate<byte> 43) 0))
check "encodeHdr neg off" (not (encodeHdr sampleHdr hdrBuf -1))
check "encodeHdr off past end" (not (encodeHdr sampleHdr hdrBuf 13))
check "encodeHdr huge off" (not (encodeHdr sampleHdr hdrBuf System.Int32.MaxValue))

let mutateAndDecode (f: byte[] -> unit) =
    let b = Array.copy hdrBuf
    f b
    decodeHdr b 0

check "reject type=0" (mutateAndDecode (fun b -> b.[28] <- 0uy; b.[29] <- 0uy) |> Option.isNone)
check "reject type=2 (seqpacket)" (mutateAndDecode (fun b -> b.[28] <- 2uy; b.[29] <- 0uy) |> Option.isNone)
check "reject type=0xFFFF" (mutateAndDecode (fun b -> b.[28] <- 0xFFuy; b.[29] <- 0xFFuy) |> Option.isNone)
check "reject op=OP_INVALID(0)" (mutateAndDecode (fun b -> b.[30] <- 0uy; b.[31] <- 0uy) |> Option.isNone)
check "reject op=8" (mutateAndDecode (fun b -> b.[30] <- 8uy; b.[31] <- 0uy) |> Option.isNone)
check "reject op=0xFFFF" (mutateAndDecode (fun b -> b.[30] <- 0xFFuy; b.[31] <- 0xFFuy) |> Option.isNone)
check "reject len=65537" (mutateAndDecode (fun b -> b.[24] <- 1uy; b.[25] <- 0uy; b.[26] <- 1uy; b.[27] <- 0uy) |> Option.isNone)
check "reject len=0xFFFFFFFF" (mutateAndDecode (fun b -> b.[24] <- 0xFFuy; b.[25] <- 0xFFuy; b.[26] <- 0xFFuy; b.[27] <- 0xFFuy) |> Option.isNone)

check "encodeHdr rejects invalid type" (not (encodeHdr { sampleHdr with Type = 2us } hdrBuf 0))
check "encodeHdr rejects OP_INVALID" (not (encodeHdr { sampleHdr with Op = 0us } hdrBuf 0))
check "encodeHdr rejects op=8" (not (encodeHdr { sampleHdr with Op = 8us } hdrBuf 0))
check "encodeHdr rejects len=65537" (not (encodeHdr { sampleHdr with Len = 65537u } hdrBuf 0))

// Every valid op 1..7 round-trips cleanly
for op = OP_REQUEST to OP_CREDIT_REQUEST do
    let h = mkGuestHdr 3UL 1000u 2000u 0u op 0u 65536u 0u
    let b = Array.zeroCreate<byte> hdrSize
    check (sprintf "op %d encode" op) (encodeHdr h b 0)
    checkEq (sprintf "op %d decode" op) (Some h) (decodeHdr b 0)

// ============================================================================
// 4. Listen allowlist (fail closed with OP_RST) & CID validation
// ============================================================================

let guestCid = 3UL
let mux = createMux guestCid

check "unlistened port default false" (not (isPortListening mux 5000u))

// Unlistened port request -> OP_RST with swapped ports & CIDs
let reqUnlistened = mkGuestHdr guestCid 40001u 5000u 0u OP_REQUEST 0u 65536u 0u
checkEq "unlistened returns -1" -1 (handleGuestPacket mux reqUnlistened [||] 0)
checkEq "unlistened active streams=0" 0 (activeStreamCount mux)
match nextTxPacket mux with
| None -> check "unlistened emits OP_RST" false
| Some p ->
    checkEq "unlistened op=OP_RST" (uint16 OP_RST) p.Hdr.Op
    checkEq "unlistened rst srcCid" VSOCK_CID_HOST p.Hdr.SrcCid
    checkEq "unlistened rst dstCid" guestCid p.Hdr.DstCid
    checkEq "unlistened rst srcPort" 5000u p.Hdr.SrcPort
    checkEq "unlistened rst dstPort" 40001u p.Hdr.DstPort
    checkEq "unlistened rst len" 0u p.Hdr.Len

// OP_RST for unknown tuple must NOT emit an RST back (no RST storm)
let strayRst = mkGuestHdr guestCid 40001u 5000u 0u OP_RST 0u 0u 0u
checkEq "stray RST returns -1" -1 (handleGuestPacket mux strayRst [||] 0)
check "stray RST emits nothing" (nextTxPacket mux |> Option.isNone)

// Spoofed srcCid rejected with OP_RST
check "listen 5000" (listenPort mux 5000u)
let spoofReq = mkGuestHdr 99UL 40002u 5000u 0u OP_REQUEST 0u 65536u 0u
checkEq "spoofed srcCid returns -1" -1 (handleGuestPacket mux spoofReq [||] 0)
match nextTxPacket mux with
| Some p ->
    checkEq "spoofed srcCid emits OP_RST" (uint16 OP_RST) p.Hdr.Op
    checkEq "spoofed srcCid rst dstCid echoes spoof" 99UL p.Hdr.DstCid
| None -> check "spoofed srcCid emits OP_RST" false

// Wrong dstCid rejected with OP_RST
let badDstReq = { reqUnlistened with DstCid = 7UL }
checkEq "wrong dstCid returns -1" -1 (handleGuestPacket mux badDstReq [||] 0)
match nextTxPacket mux with
| Some p -> checkEq "wrong dstCid emits OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "wrong dstCid emits OP_RST" false

// Reserved guest CIDs (0, 1, 2) fail closed
for badCid in [ 0UL; 1UL; 2UL ] do
    let m = createMux badCid
    check (sprintf "listen on bad cid %d" badCid) (listenPort m 5000u)
    checkEq (sprintf "hostOpen rejects cid %d" badCid) -1 (hostOpen m 5000u 1000u)
    let r = mkGuestHdr badCid 1000u 5000u 0u OP_REQUEST 0u 65536u 0u
    checkEq (sprintf "guest OP_REQUEST rejects cid %d" badCid) -1 (handleGuestPacket m r [||] 0)
    match nextTxPacket m with
    | Some p -> checkEq (sprintf "bad cid %d OP_RST" badCid) (uint16 OP_RST) p.Hdr.Op
    | None -> check (sprintf "bad cid %d emits OP_RST" badCid) false

// Control packet carrying payload rejected with OP_RST
let badCtrl = mkGuestHdr guestCid 40003u 5000u 4u OP_REQUEST 0u 65536u 0u
checkEq "ctrl with payload rejected" -1 (handleGuestPacket mux badCtrl [| 1uy; 2uy; 3uy; 4uy |] 0)
match nextTxPacket mux with
| Some p -> checkEq "ctrl with payload OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "ctrl with payload emits OP_RST" false

// handleGuestFrame validates exact length = hdrSize + hdr.Len
let shortFrame = Array.zeroCreate<byte> (hdrSize + 3)
ignore (encodeHdr (mkGuestHdr guestCid 40004u 5000u 10u OP_RW 0u 65536u 0u) shortFrame 0)
checkEq "short frame rejected" -1 (handleGuestFrame mux shortFrame 0 shortFrame.Length)
match nextTxPacket mux with
| Some p -> checkEq "short frame emits OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "short frame emits OP_RST" false

// ============================================================================
// 5. Full guest-to-host handshake (REQUEST/RESPONSE/RW/SHUTDOWN/RST)
// ============================================================================

let g2hReq = mkGuestHdr guestCid 41000u 5000u 0u OP_REQUEST 0u 32768u 0u
let sid1 = handleGuestPacket mux g2hReq [||] 0
check "g2h stream allocated" (sid1 >= 0)
checkEq "g2h state Connected" Connected (streamState mux sid1)
checkEq "g2h peerFreeSpace=32768" 32768u (streamPeerFreeSpace mux sid1)
match nextTxPacket mux with
| Some p ->
    checkEq "g2h RESPONSE op" (uint16 OP_RESPONSE) p.Hdr.Op
    checkEq "g2h RESPONSE srcPort" 5000u p.Hdr.SrcPort
    checkEq "g2h RESPONSE dstPort" 41000u p.Hdr.DstPort
    checkEq "g2h RESPONSE buf_alloc" (uint32 streamBufBytes) p.Hdr.BufAlloc
    checkEq "g2h RESPONSE fwd_cnt" 0u p.Hdr.FwdCnt
| None -> check "g2h emits OP_RESPONSE" false

// Duplicate OP_REQUEST on active tuple -> OP_RST and reset
let g2hDup = mkGuestHdr guestCid 41000u 5000u 0u OP_REQUEST 0u 32768u 0u
checkEq "dup request rejected" -1 (handleGuestPacket mux g2hDup [||] 0)
checkEq "dup request closed slot" Closed (streamState mux sid1)
match nextTxPacket mux with
| Some p -> checkEq "dup request emits OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "dup request emits OP_RST" false

// Re-open cleanly via handleGuestFrame
let sid1b = handleGuestFrame mux (mkFrame g2hReq [||]) 0 hdrSize
check "reopen g2h ok" (sid1b >= 0)
ignore (nextTxPacket mux)

// Guest -> Host RW
let msgG2H = patternBytes 1024 17
let rwIn = mkGuestHdr guestCid 41000u 5000u (uint32 msgG2H.Length) OP_RW 0u 32768u 0u
checkEq "g2h rw accepted" sid1b (handleGuestFrame mux (mkFrame rwIn msgG2H) 0 (hdrSize + msgG2H.Length))
checkEq "g2h rx avail=1024" 1024 (streamRxAvailable mux sid1b)

// Host -> Guest RW
let msgH2G = patternBytes 512 91
checkEq "h2g send=512" 512 (hostSend mux sid1b msgH2G 0 msgH2G.Length)
checkEq "h2g txCnt=512" 512u (streamTxCnt mux sid1b)
checkEq "h2g peerFree=32256" 32256u (streamPeerFreeSpace mux sid1b)
match nextTxPacket mux with
| Some p ->
    checkEq "h2g RW op" (uint16 OP_RW) p.Hdr.Op
    checkEq "h2g RW len" 512u p.Hdr.Len
    checkEq "h2g RW payload" msgH2G p.Payload
    checkEq "h2g RW fwd_cnt still 0" 0u p.Hdr.FwdCnt
| None -> check "h2g emits OP_RW" false

// Host reads G2H data
let recvBuf = Array.zeroCreate<byte> 1024
checkEq "g2h recv=1024" 1024 (hostRecv mux sid1b recvBuf 0 recvBuf.Length)
checkEq "g2h recv payload" msgG2H recvBuf
checkEq "g2h fwdCnt=1024" 1024u (streamFwdCnt mux sid1b)

// pollCreditUpdate emits OP_CREDIT_UPDATE once for freed 1024 bytes
checkEq "pollCreditUpdate emits 1" 1 (pollCreditUpdate mux)
match nextTxPacket mux with
| Some p ->
    checkEq "credit update op" (uint16 OP_CREDIT_UPDATE) p.Hdr.Op
    checkEq "credit update buf_alloc" (uint32 streamBufBytes) p.Hdr.BufAlloc
    checkEq "credit update fwd_cnt" 1024u p.Hdr.FwdCnt
| None -> check "credit update emitted" false
checkEq "pollCreditUpdate idempotent" 0 (pollCreditUpdate mux)

// Guest half-close SHUTDOWN_SEND -> host state ShutdownRcv
let sdSend = mkGuestHdr guestCid 41000u 5000u 0u OP_SHUTDOWN (uint32 SHUTDOWN_SEND) 32768u 512u
// Send one small RW before shutdown so we verify it can still be drained after ShutdownRcv
let tailMsg = [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
let tailRw = mkGuestHdr guestCid 41000u 5000u 4u OP_RW 0u 32768u 512u
checkEq "pre-shutdown rw ok" sid1b (handleGuestPacket mux tailRw tailMsg 0)
checkEq "guest SHUTDOWN_SEND ok" sid1b (handleGuestPacket mux sdSend [||] 0)
checkEq "state after guest SHUTDOWN_SEND" ShutdownRcv (streamState mux sid1b)

// Host can still drain buffered bytes and send in ShutdownRcv
let tailDst = Array.zeroCreate<byte> 4
checkEq "drain after ShutdownRcv" 4 (hostRecv mux sid1b tailDst 0 4)
checkEq "drain bytes match" tailMsg tailDst
checkEq "hostSend still allowed in ShutdownRcv" 4 (hostSend mux sid1b tailMsg 0 4)
ignore (nextTxPacket mux)

// Subsequent guest OP_RW in ShutdownRcv triggers OP_RST & closes slot
let illegalRw = mkGuestHdr guestCid 41000u 5000u 1u OP_RW 0u 32768u 516u
checkEq "rw after guest SHUTDOWN_SEND rejected" -1 (handleGuestPacket mux illegalRw [| 1uy |] 0)
checkEq "stream closed on illegal rw" Closed (streamState mux sid1b)
match nextTxPacket mux with
| Some p -> checkEq "illegal rw emits OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "illegal rw emits OP_RST" false

// unlistenPort blocks NEW connections while keeping existing ones alive
let existingSid = handleGuestPacket mux (mkGuestHdr guestCid 41001u 5000u 0u OP_REQUEST 0u 16384u 0u) [||] 0
check "existing stream opened" (existingSid >= 0)
ignore (nextTxPacket mux)
check "unlisten 5000" (unlistenPort mux 5000u)
check "unlisten 5000 again false" (not (unlistenPort mux 5000u))
checkEq "new req after unlisten rejected" -1 (handleGuestPacket mux (mkGuestHdr guestCid 41002u 5000u 0u OP_REQUEST 0u 16384u 0u) [||] 0)
match nextTxPacket mux with
| Some p -> checkEq "after unlisten OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "after unlisten emits OP_RST" false
checkEq "existing stream stays Connected" Connected (streamState mux existingSid)
check "hostReset existing" (hostReset mux existingSid)
checkEq "existing reset Closed" Closed (streamState mux existingSid)
match nextTxPacket mux with
| Some p -> checkEq "hostReset emits OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "hostReset emits OP_RST" false

// ============================================================================
// 6. Full host-to-guest handshake (hostOpen / RESPONSE / half-close / close)
// ============================================================================

let sid2 = hostOpen mux 60000u 9000u
check "hostOpen ok" (sid2 >= 0)
checkEq "hostOpen state Connecting" Connecting (streamState mux sid2)
checkEq "hostOpen duplicate fails" -1 (hostOpen mux 60000u 9000u)
checkEq "hostSend while Connecting fails" -1 (hostSend mux sid2 [| 1uy |] 0 1)
match nextTxPacket mux with
| Some p ->
    checkEq "hostOpen op=OP_REQUEST" (uint16 OP_REQUEST) p.Hdr.Op
    checkEq "hostOpen srcPort" 60000u p.Hdr.SrcPort
    checkEq "hostOpen dstPort" 9000u p.Hdr.DstPort
    checkEq "hostOpen dstCid" guestCid p.Hdr.DstCid
| None -> check "hostOpen emits OP_REQUEST" false

let resp = mkGuestHdr guestCid 9000u 60000u 0u OP_RESPONSE 0u 4096u 0u
checkEq "guest OP_RESPONSE accepted" sid2 (handleGuestPacket mux resp [||] 0)
checkEq "state after RESPONSE" Connected (streamState mux sid2)
checkEq "peerFree after RESPONSE" 4096u (streamPeerFreeSpace mux sid2)

// Unexpected second OP_RESPONSE triggers OP_RST
let sid2Tmp = hostOpen mux 60001u 9001u
ignore (nextTxPacket mux)
checkEq "tmp response ok" sid2Tmp (handleGuestPacket mux (mkGuestHdr guestCid 9001u 60001u 0u OP_RESPONSE 0u 4096u 0u) [||] 0)
checkEq "second response rejected" -1 (handleGuestPacket mux (mkGuestHdr guestCid 9001u 60001u 0u OP_RESPONSE 0u 4096u 0u) [||] 0)
checkEq "second response closed" Closed (streamState mux sid2Tmp)
match nextTxPacket mux with
| Some p -> checkEq "second response OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "second response emits OP_RST" false

// Host half-close SHUTDOWN_SEND -> ShutdownSend
check "hostShutdown SEND" (hostShutdown mux sid2 SHUTDOWN_SEND)
checkEq "state ShutdownSend" ShutdownSend (streamState mux sid2)
checkEq "hostSend denied in ShutdownSend" -1 (hostSend mux sid2 [| 1uy |] 0 1)
match nextTxPacket mux with
| Some p ->
    checkEq "hostShutdown op" (uint16 OP_SHUTDOWN) p.Hdr.Op
    checkEq "hostShutdown flags" (uint32 SHUTDOWN_SEND) p.Hdr.Flags
| None -> check "hostShutdown emits OP_SHUTDOWN" false

// Guest can still send RW in ShutdownSend
checkEq "guest rw allowed in ShutdownSend" sid2 (handleGuestPacket mux (mkGuestHdr guestCid 9000u 60000u 3u OP_RW 0u 4096u 0u) [| 7uy; 8uy; 9uy |] 0)
let s2Dst = Array.zeroCreate<byte> 3
checkEq "recv 3 bytes" 3 (hostRecv mux sid2 s2Dst 0 3)
checkEq "recv 3 bytes match" [| 7uy; 8uy; 9uy |] s2Dst

// hostClose transitions to Closing and sends full SHUTDOWN
check "hostClose ok" (hostClose mux sid2)
checkEq "state Closing" Closing (streamState mux sid2)
match nextTxPacket mux with
| Some p ->
    checkEq "hostClose op" (uint16 OP_SHUTDOWN) p.Hdr.Op
    checkEq "hostClose flags" (uint32 (SHUTDOWN_RCV ||| SHUTDOWN_SEND)) p.Hdr.Flags
| None -> check "hostClose emits OP_SHUTDOWN" false

// Guest OP_RST finishes teardown cleanly with no reply
checkEq "guest RST in Closing" sid2 (handleGuestPacket mux (mkGuestHdr guestCid 9000u 60000u 0u OP_RST 0u 0u 0u) [||] 0)
checkEq "state Closed after RST" Closed (streamState mux sid2)
check "no reply to RST" (nextTxPacket mux |> Option.isNone)

// ============================================================================
// 7. Multi-port mux isolation
// ============================================================================

check "listen 7000" (listenPort mux 7000u)
check "listen 7001" (listenPort mux 7001u)

let isoA = handleGuestPacket mux (mkGuestHdr guestCid 20000u 7000u 0u OP_REQUEST 0u 8192u 0u) [||] 0
let isoB = handleGuestPacket mux (mkGuestHdr guestCid 20001u 7000u 0u OP_REQUEST 0u 1024u 0u) [||] 0
let isoC = handleGuestPacket mux (mkGuestHdr guestCid 20000u 7001u 0u OP_REQUEST 0u 2048u 0u) [||] 0
check "iso streams distinct" (isoA >= 0 && isoB >= 0 && isoC >= 0 && isoA <> isoB && isoB <> isoC && isoA <> isoC)
ignore (drainAllTx mux)

let payA = patternBytes 100 1
let payB = patternBytes 200 2
let payC = patternBytes 50 3
checkEq "isoA rw" isoA (handleGuestPacket mux (mkGuestHdr guestCid 20000u 7000u 100u OP_RW 0u 8192u 0u) payA 0)
checkEq "isoB rw" isoB (handleGuestPacket mux (mkGuestHdr guestCid 20001u 7000u 200u OP_RW 0u 1024u 0u) payB 0)
checkEq "isoC rw" isoC (handleGuestPacket mux (mkGuestHdr guestCid 20000u 7001u 50u OP_RW 0u 2048u 0u) payC 0)

let dstA = Array.zeroCreate<byte> 100
let dstB = Array.zeroCreate<byte> 200
let dstC = Array.zeroCreate<byte> 50
checkEq "isoA recv" 100 (hostRecv mux isoA dstA 0 100)
checkEq "isoB recv" 200 (hostRecv mux isoB dstB 0 200)
checkEq "isoC recv" 50 (hostRecv mux isoC dstC 0 50)
checkEq "isoA data" payA dstA
checkEq "isoB data" payB dstB
checkEq "isoC data" payC dstC
checkEq "isoA peerFree" 8192u (streamPeerFreeSpace mux isoA)
checkEq "isoB peerFree" 1024u (streamPeerFreeSpace mux isoB)
checkEq "isoC peerFree" 2048u (streamPeerFreeSpace mux isoC)

// Closing isoA does not affect isoB or isoC
check "reset isoA" (hostReset mux isoA)
checkEq "isoA Closed" Closed (streamState mux isoA)
checkEq "isoB still Connected" Connected (streamState mux isoB)
checkEq "isoC still Connected" Connected (streamState mux isoC)
ignore (drainAllTx mux)
check "reset isoB" (hostReset mux isoB)
check "reset isoC" (hostReset mux isoC)
ignore (drainAllTx mux)

// ============================================================================
// 8. Credit flow control, OP_CREDIT_REQUEST, & uint32 wraparound
// ============================================================================

// Pure overflow-free credit math
checkEq "creditFree basic" 60000u (creditFree 65536u 5536u 0u)
checkEq "creditFree exact full" 0u (creditFree 65536u 65536u 0u)
checkEq "creditFree wraparound partial" 65504u (creditFree 65536u 0x00000010u 0xFFFFFFF0u)
checkEq "creditFree wraparound full" 0u (creditFree 65536u 0x0000FFF0u 0xFFFFFFF0u)
checkEq "creditFree wraparound empty" 65536u (creditFree 65536u 0x00000010u 0x00000010u)
checkEq "creditFree peer shrank bufAlloc" 0u (creditFree 2048u 4096u 0u)
checkEq "creditFree bogus ahead fwdCnt fails closed" 0u (creditFree 65536u 100u 200u)
checkEq "creditInFlight wraparound" 32u (creditInFlight 0x00000010u 0xFFFFFFF0u)

let cSid = handleGuestPacket mux (mkGuestHdr guestCid 30000u 7000u 0u OP_REQUEST 0u 100u 0u) [||] 0
check "credit stream ok" (cSid >= 0)
ignore (nextTxPacket mux)

// hostSend caps to peerBufAlloc=100
let bigSend = patternBytes 250 42
checkEq "send capped at 100" 100 (hostSend mux cSid bigSend 0 250)
checkEq "peerFree now 0" 0u (streamPeerFreeSpace mux cSid)
checkEq "send blocked when window 0" 0 (hostSend mux cSid bigSend 100 150)
ignore (nextTxPacket mux)

// requestCredit helper emits OP_CREDIT_REQUEST
check "requestCredit ok" (requestCredit mux cSid)
match nextTxPacket mux with
| Some p -> checkEq "requestCredit op" (uint16 OP_CREDIT_REQUEST) p.Hdr.Op
| None -> check "requestCredit emitted" false

// Peer OP_CREDIT_UPDATE opens window by 60 bytes
checkEq "peer credit update ok" cSid (handleGuestPacket mux (mkGuestHdr guestCid 30000u 7000u 0u OP_CREDIT_UPDATE 0u 100u 60u) [||] 0)
checkEq "peerFree now 60" 60u (streamPeerFreeSpace mux cSid)
checkEq "send resumes for 60 bytes" 60 (hostSend mux cSid bigSend 100 150)
ignore (nextTxPacket mux)

// Guest OP_CREDIT_REQUEST triggers OP_CREDIT_UPDATE reply
checkEq "guest credit req ok" cSid (handleGuestPacket mux (mkGuestHdr guestCid 30000u 7000u 0u OP_CREDIT_REQUEST 0u 100u 160u) [||] 0)
match nextTxPacket mux with
| Some p ->
    checkEq "credit req reply op" (uint16 OP_CREDIT_UPDATE) p.Hdr.Op
    checkEq "credit req reply buf_alloc" (uint32 streamBufBytes) p.Hdr.BufAlloc
    checkEq "credit req reply fwd_cnt" 0u p.Hdr.FwdCnt
| None -> check "credit req reply emitted" false

// Live uint32 wraparound test via HOST_TEST seedStreamCredits
check "seed wraparound credits" (seedStreamCredits mux cSid 0xFFFFFFF0u 0xFFFFFFF0u 0xFFFFFFF0u 64u 0xFFFFFFF0u)
let wrapTx = patternBytes 48 55
checkEq "wraparound hostSend 48" 48 (hostSend mux cSid wrapTx 0 48)
checkEq "wraparound txCnt=0x20" 0x00000020u (streamTxCnt mux cSid)
checkEq "wraparound peerFree=16" 16u (streamPeerFreeSpace mux cSid)
ignore (nextTxPacket mux)

// Peer advances fwd_cnt across 0xFFFFFFFF -> 0x00000010 (freed 32 bytes)
checkEq "wraparound credit update" cSid (handleGuestPacket mux (mkGuestHdr guestCid 30000u 7000u 0u OP_CREDIT_UPDATE 0u 64u 0x00000010u) [||] 0)
checkEq "wraparound peerFree=48" 48u (streamPeerFreeSpace mux cSid)

// Guest sends 48 bytes across RX wraparound (0xFFFFFFF0 -> 0x00000020)
let wrapRx = patternBytes 48 77
checkEq "wraparound guest rw" cSid (handleGuestPacket mux (mkGuestHdr guestCid 30000u 7000u 48u OP_RW 0u 64u 0x00000010u) wrapRx 0)
let wrapDst = Array.zeroCreate<byte> 48
checkEq "wraparound hostRecv" 48 (hostRecv mux cSid wrapDst 0 48)
checkEq "wraparound rx bytes" wrapRx wrapDst
checkEq "wraparound fwdCnt=0x20" 0x00000020u (streamFwdCnt mux cSid)
checkEq "wraparound pollCreditUpdate=1" 1 (pollCreditUpdate mux)
match nextTxPacket mux with
| Some p -> checkEq "wraparound credit fwd_cnt" 0x00000020u p.Hdr.FwdCnt
| None -> check "wraparound credit update emitted" false

// RX internal ring buffer wraparound across 65536 bytes
let chunk50k = patternBytes 50000 13
let read40k = Array.zeroCreate<byte> 40000
let chunk50kB = patternBytes 50000 29
let read10k = Array.zeroCreate<byte> 10000
let read50k = Array.zeroCreate<byte> 50000
checkEq "ring write 50k" cSid (handleGuestPacket mux (mkGuestHdr guestCid 30000u 7000u 50000u OP_RW 0u 64u 0x00000010u) chunk50k 0)
checkEq "ring read 40k" 40000 (hostRecv mux cSid read40k 0 40000)
checkEq "ring write 50k wrap" cSid (handleGuestPacket mux (mkGuestHdr guestCid 30000u 7000u 50000u OP_RW 0u 64u 0x00000010u) chunk50kB 0)
checkEq "ring avail 60k" 60000 (streamRxAvailable mux cSid)
checkEq "ring read rem 10k" 10000 (hostRecv mux cSid read10k 0 10000)
checkEq "ring read wrap 50k" 50000 (hostRecv mux cSid read50k 0 50000)
checkEq "ring first 40k exact" chunk50k.[0..39999] read40k
checkEq "ring rem 10k exact" chunk50k.[40000..49999] read10k
checkEq "ring wrapped 50k exact" chunk50kB read50k
check "reset cSid" (hostReset mux cSid)
ignore (drainAllTx mux)

// ============================================================================
// 9. Window-overflow protection (peer exceeds advertised buf_alloc -> OP_RST)
// ============================================================================

let wSid = handleGuestPacket mux (mkGuestHdr guestCid 31000u 7000u 0u OP_REQUEST 0u 4096u 0u) [||] 0
check "overflow test stream ok" (wSid >= 0)
ignore (nextTxPacket mux)

let fill64k = patternBytes streamBufBytes 3
checkEq "exact window fill ok" wSid (handleGuestPacket mux (mkGuestHdr guestCid 31000u 7000u (uint32 streamBufBytes) OP_RW 0u 4096u 0u) fill64k 0)
checkEq "rx avail full 64k" streamBufBytes (streamRxAvailable mux wSid)

// 1 byte over advertised window -> OP_RST and slot wiped
checkEq "1-byte window overflow rejected" -1 (handleGuestPacket mux (mkGuestHdr guestCid 31000u 7000u 1u OP_RW 0u 4096u 0u) [| 0xFFuy |] 0)
checkEq "overflow stream Closed" Closed (streamState mux wSid)
checkEq "overflow rx cleared" 0 (streamRxAvailable mux wSid)
match nextTxPacket mux with
| Some p ->
    checkEq "overflow emits OP_RST" (uint16 OP_RST) p.Hdr.Op
    checkEq "overflow rst dstPort" 31000u p.Hdr.DstPort
| None -> check "overflow emits OP_RST" false

// ============================================================================
// 10. Stream-table exhaustion (33rd stream -> OP_RST)
// ============================================================================

let exhaustMux = createMux 5UL
check "exhaust listen 8000" (listenPort exhaustMux 8000u)
let sids = Array.zeroCreate<int> maxStreams
for i = 0 to maxStreams - 1 do
    let sid = handleGuestPacket exhaustMux (mkGuestHdr 5UL (uint32 (10000 + i)) 8000u 0u OP_REQUEST 0u 4096u 0u) [||] 0
    sids.[i] <- sid
    check (sprintf "stream %d allocated" i) (sid >= 0)
    ignore (nextTxPacket exhaustMux)

checkEq "active streams=32" maxStreams (activeStreamCount exhaustMux)

// 33rd guest OP_REQUEST -> OP_RST
checkEq "33rd guest request rejected" -1 (handleGuestPacket exhaustMux (mkGuestHdr 5UL 20000u 8000u 0u OP_REQUEST 0u 4096u 0u) [||] 0)
checkEq "still 32 active" maxStreams (activeStreamCount exhaustMux)
match nextTxPacket exhaustMux with
| Some p ->
    checkEq "33rd emits OP_RST" (uint16 OP_RST) p.Hdr.Op
    checkEq "33rd rst dstPort" 20000u p.Hdr.DstPort
| None -> check "33rd emits OP_RST" false

// 33rd hostOpen -> -1
checkEq "33rd hostOpen rejected" -1 (hostOpen exhaustMux 55000u 9999u)

// Freeing 1 slot allows a new stream
check "reset slot 0" (hostReset exhaustMux sids.[0])
ignore (nextTxPacket exhaustMux)
let replacement = handleGuestPacket exhaustMux (mkGuestHdr 5UL 20000u 8000u 0u OP_REQUEST 0u 4096u 0u) [||] 0
check "replacement stream allocated" (replacement >= 0)
checkEq "active back to 32" maxStreams (activeStreamCount exhaustMux)

// Allowlist capacity cap (32 ports)
let portMux = createMux 6UL
for i = 0 to maxListenPorts - 1 do
    check (sprintf "listen port %d" i) (listenPort portMux (uint32 (1000 + i)))
check "33rd listen port rejected" (not (listenPort portMux 9999u))
check "duplicate listen port allowed (idempotent)" (listenPort portMux 1000u)

// ============================================================================
// 11. resetAll instant teardown (VM stop / compartment revocation)
// ============================================================================

let secret = patternBytes 256 0xAB
checkEq "seed secret into slot 1" sids.[1] (handleGuestPacket exhaustMux (mkGuestHdr 5UL 10001u 8000u 256u OP_RW 0u 4096u 0u) secret 0)
ignore (nextTxPacket exhaustMux)
// Leave a pending TX packet queued too
checkEq "queue tx before resetAll" 4 (hostSend exhaustMux sids.[1] [| 1uy; 2uy; 3uy; 4uy |] 0 4)
check "tx queue non-empty before resetAll" (txQueueCount exhaustMux > 0)

resetAll exhaustMux

checkEq "resetAll active=0" 0 (activeStreamCount exhaustMux)
checkEq "resetAll txQueue=0" 0 (txQueueCount exhaustMux)
check "resetAll nextTx=None" (nextTxPacket exhaustMux |> Option.isNone)
check "resetAll cleared allowlist" (not (isPortListening exhaustMux 8000u))

// Verify RX buffer bytes were actually zeroed (no cross-VM data leak)
let mutable anyNonZero = false
for i = 0 to streamBufBytes - 1 do
    if exhaustMux.Streams.[sids.[1]].RxBuf.[i] <> 0uy then
        anyNonZero <- true
check "resetAll zeroed RxBuf" (not anyNonZero)

// Previously allowed port fails closed after resetAll
checkEq "post-resetAll req rejected" -1 (handleGuestPacket exhaustMux (mkGuestHdr 5UL 30000u 8000u 0u OP_REQUEST 0u 4096u 0u) [||] 0)
match nextTxPacket exhaustMux with
| Some p -> checkEq "post-resetAll emits OP_RST" (uint16 OP_RST) p.Hdr.Op
| None -> check "post-resetAll emits OP_RST" false

// ============================================================================
// RWL1 stream decoder, SHM pools, WindowMarking commits, and RCT1 JSON codec
// ============================================================================

let rwlMark = { Label = "DEV-WORK"; AccentRgb = 0x2563EBu; ForceSsd = true }
let rwlSess = createRwl1Session rwlMark 4 128UL 192UL true 4096
let mutable seenCommit : Rwl1CommitEvent option = None
rwlSess.OnCommit <- fun ev -> seenCommit <- Some ev

let fCreate = (encodeRwl1ShmCreate 1u 64u).Value
let fData = (encodeRwl1ShmData 1u 4u [| 0x11uy; 0x22uy; 0x33uy; 0x44uy |]).Value
let wlCommitMsg = Array.zeroCreate<byte> 8
wlCommitMsg.[0] <- 7uy // object_id = 7
wlCommitMsg.[4] <- 6uy // opcode = 6 (wl_surface.commit)
wlCommitMsg.[6] <- 8uy // size = 8
let fWire = (encodeRwl1Wire wlCommitMsg).Value
let fResize = (encodeRwl1ShmResize 1u 96u).Value
let fClose = (encodeRwl1ShmClose 1u).Value

// Feed byte-by-byte across coalesced create + data + wire commit
let streamBytes = Array.concat [| fCreate; fData; fWire |]
let mutable decodedCount = 0
for i = 0 to streamBytes.Length - 1 do
    match rwl1Feed rwlSess streamBytes i 1 with
    | Ok frs -> decodedCount <- decodedCount + frs.Length
    | Error e -> check (sprintf "rwl1 1-byte feed error %A" e) false
checkEq "rwl1 decoded 3 frames byte-by-byte" 3 decodedCount
checkEq "rwl1 active pools = 1" 1 rwlSess.ActivePools
checkEq "rwl1 total pool bytes = 64" 64UL rwlSess.TotalPoolBytes
checkEq "rwl1 surface commits = 1" 1 rwlSess.SurfaceCommits
match rwl1GetPoolBytes rwlSess 1u with
| Some b ->
    checkEq "rwl1 shm byte[4]" 0x11uy b.[4]
    checkEq "rwl1 shm byte[7]" 0x44uy b.[7]
| None -> check "rwl1 pool 1 bytes present" false
match seenCommit with
| Some ev ->
    checkEq "rwl1 commit marking label" "DEV-WORK" ev.Marking.Label
    checkEq "rwl1 commit marking accent" 0x2563EBu ev.Marking.AccentRgb
    check "rwl1 commit marking forceSsd" ev.Marking.ForceSsd
    checkEq "rwl1 commit seq" 1 ev.CommitSeq
| None -> check "rwl1 OnCommit fired" false
let tel = rwl1FormatTelemetry rwlSess
check "rwl1 telemetry has label" (tel.Contains("label=DEV-WORK"))
check "rwl1 telemetry has accent" (tel.Contains("accent=0x2563eb"))
check "rwl1 telemetry has commits=1" (tel.Contains("commits=1"))

// Resize & close
match rwl1Feed rwlSess fResize 0 fResize.Length with
| Ok frs -> checkEq "rwl1 resize decoded" 1 frs.Length
| Error _ -> check "rwl1 resize failed" false
checkEq "rwl1 resized pool bytes" 96UL rwlSess.TotalPoolBytes
match rwl1Feed rwlSess fClose 0 fClose.Length with
| Ok frs -> checkEq "rwl1 close decoded" 1 frs.Length
| Error _ -> check "rwl1 close failed" false
checkEq "rwl1 active pools after close" 0 rwlSess.ActivePools
checkEq "rwl1 total bytes after close" 0UL rwlSess.TotalPoolBytes

// Negative RWL1 tests: OOB write, duplicate pool, bad magic poisoning
let rwlNeg1 = createRwl1Session rwlMark 2 64UL 64UL true 4096
let _ = rwl1Feed rwlNeg1 (encodeRwl1ShmCreate 2u 16u).Value 0 ((encodeRwl1ShmCreate 2u 16u).Value.Length)
let fOob = (encodeRwl1ShmData 2u 0xFFFFFFFCu [| 1uy; 2uy; 3uy; 4uy; 5uy |]).Value
match rwl1Feed rwlNeg1 fOob 0 fOob.Length with
| Error Rwl1PoolOutOfBounds -> check "rwl1 overflow OOB rejected" true
| other -> check (sprintf "rwl1 expected OOB, got %A" other) false

let rwlNeg2 = createRwl1Session rwlMark 2 64UL 64UL true 4096
let badMagic = Array.copy fClose
badMagic.[0] <- 0xFFuy
match rwl1Feed rwlNeg2 badMagic 0 badMagic.Length with
| Error (Rwl1BadMagic _) -> check "rwl1 bad magic rejected" true
| _ -> check "rwl1 bad magic expected error" false
// Subsequent valid frame stays poisoned
match rwl1Feed rwlNeg2 fCreate 0 fCreate.Length with
| Error (Rwl1BadMagic _) -> check "rwl1 stays poisoned" true
| _ -> check "rwl1 should stay poisoned" false

// Reset clears poison and state
resetRwl1Session rwlNeg2
match rwl1Feed rwlNeg2 fCreate 0 fCreate.Length with
| Ok frs -> checkEq "rwl1 reset clears poison" 1 frs.Length
| Error _ -> check "rwl1 reset failed" false

// RCT1 framing + strict flat JSON parser
let rctDec = createRct1Decoder 4096
let rctPkt1 = (rct1EncodeText RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"health\"}").Value
let rctPkt2 = (rct1EncodeText RCT1_PORTAL_FILE_OPEN "{\"op\":\"read\",\"path\":\"a/b.txt\"}").Value
let rctStream = Array.concat [| rctPkt1; rctPkt2 |]
let mutable rctCount = 0
for i = 0 to rctStream.Length - 1 do
    match rct1Feed rctDec rctStream i 1 with
    | Ok frs -> rctCount <- rctCount + frs.Length
    | Error e -> check (sprintf "rct1 1-byte feed error %s" e) false
checkEq "rct1 decoded 2 frames byte-by-byte" 2 rctCount

match rct1ParseFlatStringJson (asciiToBytes "{\"k\":\"v\\\"1\\n2\"}") true with
| Ok kv ->
    checkEq "rct1 json pair count" 1 kv.Length
    checkEq "rct1 json unescaped value" ("k", "v\"1\n2") kv.[0]
| Error e -> check (sprintf "rct1 json parse error %s" e) false
match rct1ParseFlatStringJson (asciiToBytes "{\"a\":\"1\",\"a\":\"2\"}") false with
| Error "duplicate_key" -> check "rct1 json rejects duplicate key" true
| _ -> check "rct1 json should reject duplicate key" false
match rct1ParseFlatStringJson (asciiToBytes "{\"a\":\"1\"} junk") false with
| Error "trailing_bytes" -> check "rct1 json rejects trailing bytes" true
| _ -> check "rct1 json should reject trailing bytes" false

printfn "hv_vsock tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
