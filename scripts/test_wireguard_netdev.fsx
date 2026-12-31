// End-to-end 2-peer WireGuard handshake + zero-copy NetBuf NdVmDriver test.
// Run on host: dotnet fsi --define:WG_STANDALONE scripts/test_wireguard_netdev.fsx
// Also verified natively via rbtc --run --define:WG_STANDALONE --define:RBT!

#if INTERACTIVE
#load "../drivers/network/wireguard.fs"
#endif

open WireGuardNetdev

let private fail (msg: string) =
    failwith ("WG-NETDEV FAIL: " + msg)

let private assertEq (name: string) expected actual =
    if expected <> actual then
        fail (name + " mismatch")

let private assertTrue (name: string) cond =
    if not cond then
        fail name

let private packIp (a: int) (b: int) (c: int) (d: int) =
    (a <<< 24) ||| (b <<< 16) ||| (c <<< 8) ||| d

/// Write an IPv4 packet directly into a NetBuf at `off` (0 intermediate arrays).
let private writeIpv4IntoBuf (h: int) (off: int) (srcIp: int) (dstIp: int) (payloadLen: int) (seq: int) =
    let total = 20 + payloadLen
    wgBufWr8 h off 0x45uy
    wgBufWr8 h (off + 1) 0uy
    wgBufWr8 h (off + 2) (byte (total >>> 8))
    wgBufWr8 h (off + 3) (byte total)
    wgBufWr8 h (off + 4) (byte (seq >>> 8))
    wgBufWr8 h (off + 5) (byte seq)
    wgBufWr8 h (off + 6) 0x40uy
    wgBufWr8 h (off + 7) 0uy
    wgBufWr8 h (off + 8) 64uy
    wgBufWr8 h (off + 9) 17uy
    wgBufWr8 h (off + 10) 0uy
    wgBufWr8 h (off + 11) 0uy
    wgBufWr8 h (off + 12) (byte (srcIp >>> 24))
    wgBufWr8 h (off + 13) (byte (srcIp >>> 16))
    wgBufWr8 h (off + 14) (byte (srcIp >>> 8))
    wgBufWr8 h (off + 15) (byte srcIp)
    wgBufWr8 h (off + 16) (byte (dstIp >>> 24))
    wgBufWr8 h (off + 17) (byte (dstIp >>> 16))
    wgBufWr8 h (off + 18) (byte (dstIp >>> 8))
    wgBufWr8 h (off + 19) (byte dstIp)
    for i = 0 to payloadLen - 1 do
        wgBufWr8 h (off + 20 + i) (byte (((seq * 31) + (i * 17) + 7) &&& 0xFF))
    ndSetFrameOff h off
    ndSetLen h total

let private checkIpv4Payload (h: int) (off: int) (payloadLen: int) (seq: int) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < payloadLen do
        let expected = byte (((seq * 31) + (i * 17) + 7) &&& 0xFF)
        if wgBufRd8 h (off + 20 + i) <> expected then ok <- false
        i <- i + 1
    ok

let runAll () : int =
    wgSimPoolInit 64

    // 1. Key generation & Ring-0 NdVmDriver ports for Peer A and Peer B.
    let keyA = wgGenerateKeyPair ()
    let keyB = wgGenerateKeyPair ()
    let psk  = Array.create 32 0xA5uy

    let portA = ndVmPortCreate 1
    let portB = ndVmPortCreate 2
    let wireAtoB = wgSimQueueCreate 128
    let wireBtoA = wgSimQueueCreate 128

    let epA : WgPeerEndpoint =
        { LocalMac = [| 0x52uy; 0x54uy; 0x00uy; 0x11uy; 0x11uy; 0x01uy |]
          RemoteMac = [| 0x52uy; 0x54uy; 0x00uy; 0x22uy; 0x22uy; 0x02uy |]
          InnerDstMac = [| 0x52uy; 0x54uy; 0x00uy; 0xAAuy; 0x00uy; 0x01uy |]
          InnerSrcMac = [| 0x52uy; 0x54uy; 0x00uy; 0xBBuy; 0x00uy; 0x01uy |]
          LocalOuterIp = packIp 192 168 100 1
          RemoteOuterIp = packIp 192 168 100 2
          LocalUdpPort = 51820
          RemoteUdpPort = 51821
          AllowedNet = packIp 10 99 0 0
          AllowedMask = packIp 255 255 0 0 }

    let epB : WgPeerEndpoint =
        { LocalMac = [| 0x52uy; 0x54uy; 0x00uy; 0x22uy; 0x22uy; 0x02uy |]
          RemoteMac = [| 0x52uy; 0x54uy; 0x00uy; 0x11uy; 0x11uy; 0x01uy |]
          InnerDstMac = [| 0x52uy; 0x54uy; 0x00uy; 0xAAuy; 0x00uy; 0x02uy |]
          InnerSrcMac = [| 0x52uy; 0x54uy; 0x00uy; 0xBBuy; 0x00uy; 0x02uy |]
          LocalOuterIp = packIp 192 168 100 2
          RemoteOuterIp = packIp 192 168 100 1
          LocalUdpPort = 51821
          RemoteUdpPort = 51820
          AllowedNet = packIp 10 99 0 0
          AllowedMask = packIp 255 255 0 0 }

    let tunA = Option.get (wgCreateTunnel keyA keyB.Public psk epA WgL3RawIp portA 0)
    let tunB = Option.get (wgCreateTunnel keyB keyA.Public psk epB WgL3RawIp portB 0)
    assertTrue "Ring-0 register A" (wgRegisterRing0 tunA)
    assertTrue "Ring-0 register B" (wgRegisterRing0 tunB)
    assertTrue "portA registered" portA.registered
    assertTrue "portB registered" portB.registered

    // 2. Full Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s handshake between A and B.
    let initMsg, pendingA = wgCreateInitiation keyA keyB.Public 1000L
    assertEq "initiation length" 148 initMsg.Length
    assertEq "initiation type" wgMsgInitiation initMsg.[0]

    let respMsg, sessB =
        match wgAcceptInitiationAndRespond keyB keyA.Public psk initMsg 1005L with
        | Some x -> x
        | None -> fail "Responder rejected valid initiation"
    assertEq "response length" 92 respMsg.Length
    assertEq "response type" wgMsgResponse respMsg.[0]

    let sessA =
        match wgFinishInitiation keyA psk pendingA respMsg 1010L with
        | Some s -> s
        | None -> fail "Initiator rejected valid response"

    // Both peers must agree on the 32-byte Noise handshake hash!
    assertEq "handshake hash len" 32 sessA.HandshakeHash.Length
    for i = 0 to 31 do
        assertEq "handshake hash byte" sessA.HandshakeHash.[i] sessB.HandshakeHash.[i]

    wgInstallSession tunA sessA
    wgInstallSession tunB sessB

    // 3. 1,000 encrypted TX/RX packets across 2 NdVmDriver peers (500 A->B, 500 B->A)
    //    proving exact NetBuf handle preservation, offset 128 -> 70 -> 128,
    //    copies = 0, NetBuf allocs = 0, heap allocs = 0!
    let h = wgSimBufAlloc ()
    assertTrue "pre-allocated NetBuf valid" (h > 0)

    let ipA = packIp 10 99 0 1
    let ipB = packIp 10 99 0 2

    // Warm up 4 packets before measuring allocations.
    for seq = 0 to 3 do
        writeIpv4IntoBuf h ndHeadroom ipA ipB 128 seq
        assertEq "warmup tx" WgOk (wgTxForwardZeroCopy tunA wireAtoB h 2000L)
        let hWire = wgSimQueuePop wireAtoB
        assertEq "warmup handle tx" h hWire
        assertEq "warmup outer off" wgOuterEthOffL3 (ndFrameOff hWire)
        assertEq "warmup rx" WgOk (wgRxForwardZeroCopy tunB hWire 2000L)
        let hInner = wgSimQueuePop tunB.InnerDriver.rx
        assertEq "warmup handle rx" h hInner
        assertEq "warmup inner off" ndHeadroom (ndFrameOff hInner)
        assertTrue "warmup payload" (checkIpv4Payload hInner ndHeadroom 128 seq)

    let allocBefore = wgSimAllocCount
    let copyBefore = wgSimCopyCount
#if !RBT
    let gcBefore = System.GC.GetAllocatedBytesForCurrentThread()
#endif

    let totalPackets = 1000
    for seq = 0 to totalPackets - 1 do
        let payloadLen = 64 + ((seq * 13) % 1200)
        if seq % 2 = 0 then
            // A -> B
            writeIpv4IntoBuf h ndHeadroom ipA ipB payloadLen seq
            let txRes = wgTxForwardZeroCopy tunA wireAtoB h (3000L + int64 seq)
            if txRes <> WgOk then fail "A->B tx"
            let hWire = wgSimQueuePop wireAtoB
            if hWire <> h then fail "A->B exact NetBuf handle on wire"
            if ndFrameOff hWire <> 70 then fail "A->B outer Eth offset = 70"
            let rxRes = wgRxForwardZeroCopy tunB hWire (3000L + int64 seq)
            if rxRes <> WgOk then fail "A->B rx"
            let hInner = wgSimQueuePop tunB.InnerDriver.rx
            if hInner <> h then fail "A->B exact NetBuf handle delivered"
            if ndFrameOff hInner <> 128 then fail "A->B inner IP offset = 128 (+58)"
            if ndLen hInner <> 20 + payloadLen then fail "A->B inner IP length"
            if not (checkIpv4Payload hInner 128 payloadLen seq) then fail "A->B payload intact"
        else
            // B -> A
            writeIpv4IntoBuf h ndHeadroom ipB ipA payloadLen seq
            let txRes = wgTxForwardZeroCopy tunB wireBtoA h (3000L + int64 seq)
            if txRes <> WgOk then fail "B->A tx"
            let hWire = wgSimQueuePop wireBtoA
            if hWire <> h then fail "B->A exact NetBuf handle on wire"
            if ndFrameOff hWire <> 70 then fail "B->A outer Eth offset = 70"
            let rxRes = wgRxForwardZeroCopy tunA hWire (3000L + int64 seq)
            if rxRes <> WgOk then fail "B->A rx"
            let hInner = wgSimQueuePop tunA.InnerDriver.rx
            if hInner <> h then fail "B->A exact NetBuf handle delivered"
            if ndFrameOff hInner <> 128 then fail "B->A inner IP offset = 128 (+58)"
            if ndLen hInner <> 20 + payloadLen then fail "B->A inner IP length"
            if not (checkIpv4Payload hInner 128 payloadLen seq) then fail "B->A payload intact"

    let allocDelta = wgSimAllocCount - allocBefore
    let copyDelta = wgSimCopyCount - copyBefore
    assertEq "NetBuf allocations during 1000 packets" 0L allocDelta
    assertEq "NetBuf copies during 1000 packets" 0L copyDelta
#if !RBT
    let gcDelta = System.GC.GetAllocatedBytesForCurrentThread() - gcBefore
    if gcDelta <> 0L then fail (sprintf "Managed heap bytes allocated during 1000 packets = %d" gcDelta)
#endif

    // 4. Anti-replay rejection test: capture one encrypted packet and replay it.
    let hOrig = wgSimBufAlloc ()
    let hReplay = wgSimBufAlloc ()
    writeIpv4IntoBuf hOrig ndHeadroom ipA ipB 80 9999
    assertEq "replay prep tx" WgOk (wgEncryptNetBufInPlace tunA hOrig 5000L)
    let wireOff = ndFrameOff hOrig
    let wireLen = ndLen hOrig
    // Snapshot the encrypted wire frame into hReplay (test-only capture).
    for i = 0 to wireLen - 1 do wgBufWr8 hReplay (wireOff + i) (wgBufRd8 hOrig (wireOff + i))
    ndSetFrameOff hReplay wireOff
    ndSetLen hReplay wireLen
    // First delivery succeeds.
    assertEq "replay first rx ok" WgOk (wgDecryptNetBufInPlace tunB hOrig 5000L)
    // Replaying exact same packet MUST be dropped with WgDropReplay!
    assertEq "replay duplicate dropped" WgDropReplay (wgDecryptNetBufInPlace tunB hReplay 5001L)
    assertEq "replay counter incremented" 1L tunB.Stats.RxReplays

    // 5. Tampered Poly1305 tag drop test (plaintext untouched!).
    let hTamper = wgSimBufAlloc ()
    writeIpv4IntoBuf hTamper ndHeadroom ipA ipB 96 7777
    assertEq "tamper prep tx" WgOk (wgEncryptNetBufInPlace tunA hTamper 5100L)
    let tOff = ndFrameOff hTamper
    let tLen = ndLen hTamper
    let tagLast = tOff + tLen - 1
    wgBufWr8 hTamper tagLast (wgBufRd8 hTamper tagLast ^^^ 0x01uy)
    let beforeCipherByte = wgBufRd8 hTamper (tOff + wgOuterHdrBytes)
    assertEq "tampered tag dropped" WgDropAuthFail (wgDecryptNetBufInPlace tunB hTamper 5101L)
    assertEq "tampered payload untouched" beforeCipherByte (wgBufRd8 hTamper (tOff + wgOuterHdrBytes))
    assertEq "auth fail counter incremented" 1L tunB.Stats.RxAuthFails

    // 6. Allowed-IP spoofing rejection test.
    let hSpoof = wgSimBufAlloc ()
    writeIpv4IntoBuf hSpoof ndHeadroom (packIp 10 99 0 1) (packIp 10 88 0 2) 40 8888
    assertEq "egress disallowed IP dropped" WgDropAllowedIp (wgEncryptNetBufInPlace tunA hSpoof 5200L)

    // 7. Capability-scoped per-compartment binding + instant revocation test (L2 NdVmDriver mode).
    let compPort = ndVmPortCreate 7
    let compCap =
        match wgBindCompartment 42 keyA keyB.Public psk epA WgL2Ethernet compPort with
        | Some c -> c
        | None -> fail "Compartment bind failed"
    wgInstallSession compCap.Tunnel sessA
    assertEq "compartment id" 42 compCap.CompartmentId
    assertTrue "compartment port registered" compPort.registered

    // L2 frame at ndHeadroom=128 (14B Eth + IPv4 at 142 -> outer Eth at 84!)
    let hComp = wgSimBufAlloc ()
    for i = 0 to 11 do wgBufWr8 hComp (ndHeadroom + i) 0x52uy
    wgBufWr8 hComp (ndHeadroom + 12) 0x08uy
    wgBufWr8 hComp (ndHeadroom + 13) 0x00uy
    writeIpv4IntoBuf hComp (ndHeadroom + 14) ipA ipB 64 123
    ndSetFrameOff hComp ndHeadroom
    ndSetLen hComp (14 + 20 + 64)
    assertEq "L2 compartment tx ok" WgOk (wgEncryptNetBufInPlace compCap.Tunnel hComp 6000L)
    assertEq "L2 outer Eth offset = 84" 84 (ndFrameOff hComp)

    // L2 keepalive TX (origLen=0 -> 32B WG Type 4) and L2 keepalive RX (must stay len=0 and be consumed cleanly!)
    let compPortB = ndVmPortCreate 4
    let compCapB = Option.get (wgBindCompartment 43 keyB keyA.Public psk epB WgL2Ethernet compPortB)
    wgInstallSession compCapB.Tunnel sessB
    let hKa = wgSimBufAlloc ()
    ndSetFrameOff hKa ndHeadroom
    ndSetLen hKa 0
    assertEq "L2 keepalive tx ok" WgOk (wgEncryptNetBufInPlace compCap.Tunnel hKa 6000L)
    assertEq "L2 keepalive outer off = 70" 70 (ndFrameOff hKa)
    assertEq "L2 keepalive outer len = 74" 74 (ndLen hKa)
    assertEq "L2 keepalive rx ok" WgOk (wgRxForwardZeroCopy compCapB.Tunnel hKa 6000L)
    assertEq "L2 keepalive consumed (not delivered as 14B runt Eth)" 0 compCapB.Tunnel.InnerDriver.rx.Count
    wgCompartmentRevoke compCapB

    // Revoke compartment -> all subsequent TX/RX fail closed and keys are zeroized!
    wgCompartmentRevoke compCap
    assertTrue "compartment inactive" (not compCap.Active)
    assertTrue "compartment tunnel revoked" compCap.Tunnel.Revoked
    assertEq "revoked tx fails closed" WgDropRevoked (wgEncryptNetBufInPlace compCap.Tunnel hComp 6001L)
    assertEq "revoked rx fails closed" WgDropRevoked (wgDecryptNetBufInPlace compCap.Tunnel hComp 6001L)

    wgSimBufRelease h
    wgSimBufRelease hOrig
    wgSimBufRelease hReplay
    wgSimBufRelease hTamper
    wgSimBufRelease hSpoof
    wgSimBufRelease hComp
    42

#if INTERACTIVE
let rc = runAll ()
if rc <> 42 then failwithf "FAILED rc=%d" rc
printfn "PASS: WireGuard NdVmDriver zero-copy test (1000 TX/RX pkts, 0 copies, 0 NetBuf allocs, 0 heap allocs, replay/tamper/compartment-revoke verified!)"
#endif
