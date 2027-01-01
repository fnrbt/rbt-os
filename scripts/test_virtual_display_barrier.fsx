// dotnet fsi --define:HOST_TEST scripts/test_virtual_display_barrier.fsx
//
// End-to-end verification of Stream COMPOSITOR-VIRTUAL-DISPLAY-BARRIER:
//   1. Pure-F# Noise_IK_25519_ChaChaPoly_BLAKE2s mutual auth + tamper/replay rejection.
//   2. Seamless Barrier cursor warp across Monitor A (physical) <-> Monitor B (virtual
//      Windows) + keyboard/pointer routing + local escape chord + edge return.
//   3. Zero-trust gesture-drag per-peer window authorization & input confinement
//      (unauthorized window 0 frames/bytes, Powerbox & global hotkey spoofs blocked,
//      ambient clipboard blocked, explicit single-shot paste grant delivered).
//   4. DP <-> HDMI physical-monitor input-switch handoff: authorized WinApp stays
//      seamlessly at exact geometry while unauthorized WinPrivate evacuates safely
//      to Monitor A with 0 frames & 0 metadata leaked, and both restore on replug.
//   5. Full zero-copy loopback pipeline: Compositor -> VideoCodec/1 (bsCopies=0,
//      pxCopies=0) -> Noise -> rbt-win-bridge (mfplat/d3d11 dogfood) -> ack + input
//      return -> live revokePeerSession with 0 leaked buffers/windows/presenters.

#load "../tools/hostbuild/layer/HostPrelude.fs"
#load "../os/rc_attrs.fs"
#load "../os/units.fs"
#load "../tools/hostbuild/layer/HostMem.fs"
#load "../tools/hostbuild/layer/VirtualClock.fs"
#load "../tools/hostbuild/layer/HostIrq.fs"
#load "../tools/hostbuild/layer/Raw.fs"
#load "../os/addr.fs"
#load "../os/arch/x64/hw.fs"
#load "../os/arch/x64/pci.fs"
#load "../os/time.fs"
#load "../os/hw.fs"
#load "../os/mem.fs"
#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/obj/Release/net10.0/MemBudget.protocol.g.fs"
#load "../os/mem_region_cap.fs"
#load "../lib/protocols/obj/Release/net10.0/Graphics.protocol.g.fs"
#load "../services/graphics/compositor_cap.fs"
#load "../lib/protocols/VideoCodecWire.fs"
#load "../drivers/graphics/intel/vdbox_decode.fs"
#load "../drivers/graphics/amd/vcn_codec.fs"
#load "../services/media/VideoCodecSvc.fs"
#load "../lib/protocols/RemoteDisplayWire.fs"
#load "../services/compositor/VirtualDisplay.fs"
#load "../services/remote-display/RemoteWinBridge.fs"
#load "../user/tools/rbt-win-bridge/Protocol.fs"
#load "../user/tools/rbt-win-bridge/Win32Interop.fs"
#load "../user/tools/rbt-win-bridge/BridgeClient.fs"

open System
open HostLayer
open MemRegionCap
open CompositorCap
open VideoCodecWire
open VideoCodecSvc
open RemoteDisplayWire
open VirtualDisplay
open RemoteWinBridge
open Rbt.WinBridge.Protocol
open Rbt.WinBridge.BridgeClient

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
        printfn "FAIL: %s (expected=%A actual=%A)" name expected actual

let allocOffHeapSlab (bytes: int) : struct (PAddr * KPtr * DmaAddr * GttVa) =
    let p = HostMem.allocPhys (int64 bytes)
    let k = HostMem.physToKva p
    kZero (kptrOf k) (bytes * 1<bytes>)
    let pa = paddrOf p
    let kva = kptrOf k
    let dma = dmaOfPaddr pa
    let gtt = gttVaFromDma dma
    struct (pa, kva, dma, gtt)

let isErr (r: Result<'a, 'e>) : bool =
    match r with
    | Result.Error _ -> true
    | Result.Ok _ -> false

// Real zero-copy hardware encode backend oracle wired into Wave M6 VideoCodecSvc:
// reads first luma/BGRA pixel directly from off-heap `inBuf.Kva` and writes a
// valid Annex-B H.264 NAL unit directly into off-heap `outBuf.Kva` (0 copies!).
let makeZeroCopyEncodeBackend () : HardwareCodecAdapter =
    let mutable frameCounter = 0
    { BackendKind = IntelVdboxGen12
      Supports = fun codec mode ->
          mode = Encode && (codec = H264 || codec = Hevc || codec = Vp9 || codec = Av1)
      SubmitDecode = fun _ _ _ _ _ _ _ _ _ _ -> CodecErr HardwareUnsupported
      SubmitEncode = fun _codec desc inBuf outBuf ->
          frameCounter <- frameCounter + 1
          let isKey = ((desc.Flags &&& SUBMIT_FLAG_FORCE_IDR) <> 0) || frameCounter = 1
          // Sample 4 bytes directly from off-heap surface KPtr (0 managed pixel copies!)
          let px0 = kRd8 inBuf.Kva 0<bytes>
          let px1 = kRd8 inBuf.Kva 1<bytes>
          let px2 = kRd8 inBuf.Kva 2<bytes>
          let px3 = kRd8 inBuf.Kva 3<bytes>
          let nal =
              if isKey then
                  [| 0uy; 0uy; 0uy; 1uy; 0x67uy; 0x64uy; 0x00uy; 0x28uy
                     0uy; 0uy; 0uy; 1uy; 0x68uy; 0xEEuy; 0x3Cuy; 0x80uy
                     0uy; 0uy; 0uy; 1uy; 0x65uy; 0x88uy; byte (frameCounter &&& 0xFF)
                     byte px0; byte px1; byte px2; byte px3 |]
              else
                  [| 0uy; 0uy; 0uy; 1uy; 0x41uy; 0x9Auy; byte (frameCounter &&& 0xFF)
                     byte px0; byte px1; byte px2; byte px3 |]
          for i = 0 to nal.Length - 1 do
              kWr8 outBuf.Kva (i * 1<bytes>) (int nal.[i])
          CodecOk (struct (nal.Length * 1<bytes>, isKey))
      DestroySession = fun _ _ -> () }

let mutable nextBufHandleId = 100
let makeOffHeapBinder () =
    fun (_wid: WindowId) (w: int) (h: int) ->
        let surfBytes = max 4096 (w * h * 4)
        let bsBytes = 65536
        let struct (spa, skva, sdma, sgtt) = allocOffHeapSlab surfBytes
        let struct (bpa, bkva, bdma, bgtt) = allocOffHeapSlab bsBytes
        // Stamp deterministic pixel signature directly into off-heap surface
        kWr8 skva 0<bytes> 0x22
        kWr8 skva 1<bytes> 0x44
        kWr8 skva 2<bytes> 0x66
        kWr8 skva 3<bytes> 0xFF
        nextBufHandleId <- nextBufHandleId + 2
        Result.Ok {
            SurfaceBufHandle = bufH (nextBufHandleId - 1)
            SurfaceKva = skva
            SurfacePaddr = spa
            SurfaceDma = sdma
            SurfaceGpuVa = sgtt
            SurfaceCapBytes = surfBytes * 1<bytes>
            BitstreamBufHandle = bufH nextBufHandleId
            BitstreamKva = bkva
            BitstreamPaddr = bpa
            BitstreamDma = bdma
            BitstreamGpuVa = bgtt
            BitstreamCapBytes = bsBytes * 1<bytes>
        }

let deliverAllToClient (client: WinBridgeClient) (bridge: RemoteBridgeService) (peerId: PeerId) (pkts: (PeerId * byte[]) list) =
    for (p, pkt) in pkts do
        if peerIdEquals p peerId then
            match client.HandleEncryptedHostPacket(pkt) with
            | Result.Ok (Some ackPkt) ->
                handleEncryptedPeerPacket bridge peerId ackPkt |> ignore
            | Result.Ok None -> ()
            | Result.Error e ->
                failed <- failed + 1
                printfn "FAIL: client failed to process host packet: %s" e

// ============================================================================
// Suite 1: Pure-F# Crypto & Mutual-Authenticated Noise_IK Security Gates
// ============================================================================
printfn "--- Suite 1: Pure-F# Noise_IK Mutual Auth & Tamper/Replay Gates ---"

let kpHost = noiseKeyPairFromSeed "rbt-host-static-01"
let kpPeerB = noiseKeyPairFromSeed "win-peer-b-static-01"
let kpAttacker = noiseKeyPairFromSeed "evil-rogue-peer-99"

// RFC 7748 §6.1 standard X25519 base-point vector verification
let rfc7748Sk = [| 0x77uy; 0x07uy; 0x6duy; 0x0auy; 0x73uy; 0x18uy; 0xa5uy; 0x7duy; 0x3cuy; 0x16uy; 0xc1uy; 0x72uy; 0x51uy; 0xb2uy; 0x66uy; 0x45uy; 0xdfuy; 0x4cuy; 0x2fuy; 0x87uy; 0xebuy; 0xc0uy; 0x99uy; 0x2auy; 0xb1uy; 0x77uy; 0xfbuy; 0xa5uy; 0x1duy; 0xb9uy; 0x2cuy; 0x2auy |]
let rfc7748ExpPk = [| 0x85uy; 0x20uy; 0xf0uy; 0x09uy; 0x89uy; 0x30uy; 0xa7uy; 0x54uy; 0x74uy; 0x8buy; 0x7duy; 0xdcuy; 0xb4uy; 0x3euy; 0xf7uy; 0x5auy; 0x0duy; 0xbfuy; 0x3auy; 0x0duy; 0x26uy; 0x38uy; 0x1auy; 0xf4uy; 0xebuy; 0xa4uy; 0xa9uy; 0x8euy; 0xaauy; 0x9buy; 0x4euy; 0x6auy |]
check "X25519 matches RFC 7748 §6.1 standard vector" (ctEquals (x25519Base rfc7748Sk) rfc7748ExpPk)

check "X25519 DH symmetry" (ctEquals (x25519 kpHost.PrivateKey kpPeerB.PublicKey) (x25519 kpPeerB.PrivateKey kpHost.PublicKey))
check "BLAKE2s 32-byte deterministic digest" (
    let d1 = blake2s [ [| 1uy; 2uy; 3uy |] ]
    let d2 = blake2s [ [| 1uy; 2uy; 3uy |] ]
    d1.Length = 32 && ctEquals d1 d2)

let aeadKey = blake2s [ [| 0x42uy |] ]
let aeadPt = [| 0x10uy; 0x20uy; 0x30uy; 0x40uy; 0x50uy |]
let aeadAd = [| 0xAAuy; 0xBBuy |]
let aeadCt = aeadEncrypt aeadKey 7UL aeadAd aeadPt
check "ChaCha20-Poly1305 roundtrip" (
    match aeadDecrypt aeadKey 7UL aeadAd aeadCt with
    | Result.Ok dec -> ctEquals dec aeadPt
    | Result.Error _ -> false)

let tamperedCt = Array.copy aeadCt
tamperedCt.[2] <- tamperedCt.[2] ^^^ 0x01uy
check "ChaCha20-Poly1305 rejects 1-bit ciphertext tamper" (isErr (aeadDecrypt aeadKey 7UL aeadAd tamperedCt))

let tamperedAd = Array.copy aeadAd
tamperedAd.[0] <- tamperedAd.[0] ^^^ 0x80uy
check "ChaCha20-Poly1305 rejects 1-bit AD tamper" (isErr (aeadDecrypt aeadKey 7UL tamperedAd aeadCt))

// Build full RBT-OS Compositor + VideoCodecSvc + RemoteWinBridge stack
let struct (dispMgr, seatToken) = createDisplayManager 0x12345678L
let struct (codecBroker, codecAuth) = createBroker 0x87654321L (makeZeroCopyEncodeBackend ())
let encodeGrant =
    match mintCodecGrant codecBroker codecAuth 42 CODEC_MASK_ALL MODE_MASK_ENCODE 3840 2160 4 4194304 false with
    | CodecOk g -> g
    | CodecErr e -> failwithf "mintCodecGrant failed: %A" e

let bridge = createBridgeService kpHost dispMgr codecBroker codecAuth encodeGrant (makeOffHeapBinder ())
let peerB = PeerId "win-peer-b"

let monA = addPhysicalOutput dispMgr "HDMI-1" { X = 0; Y = 0; W = 1920; H = 1080; DpiScalePct = 100 }
let monBPhys = addPhysicalOutput dispMgr "DP-1" { X = 1920; Y = 0; W = 1920; H = 1080; DpiScalePct = 100 }
let monBVirt = addVirtualRemoteOutput dispMgr peerB (Some "DP-1") { X = 1920; Y = 0; W = 1920; H = 1080; DpiScalePct = 100 } false
check "Link HDMI-1 <-> DP-1" (linkOutputEdge dispMgr monA.Id Right monBPhys.Id)
check "Link HDMI-1 <-> Virtual PeerB" (linkOutputEdge dispMgr monA.Id Right monBVirt.Id)

registerPairedPeer bridge {
    PeerId = peerB
    StaticPublicKey = kpPeerB.PublicKey
    SlotHint = Some "DP-1"
    PreferredCodec = CodecH264
    MaxWidth = 3840
    MaxHeight = 2160
    MinFrameIntervalUs = 8000UL
}

// 1a. Rogue unauthenticated peer MUST be rejected fail-closed before replying
let rogueInit, _ = noiseCreateInitiation kpAttacker "rogue-1" kpHost.PublicKey
check "Untrusted Noise peer rejected fail-closed" (isErr (acceptNoiseInitiation bridge rogueInit))
checkEq "HandshakesRejectedUntrusted = 1" 1L bridge.Telemetry.HandshakesRejectedUntrusted
check "Truncated Noise initiation rejected fail-closed" (isErr (acceptNoiseInitiation bridge [| 1uy; 2uy; 3uy |]))
checkEq "HandshakesRejectedInvalid = 1" 1L bridge.Telemetry.HandshakesRejectedInvalid

// 1b. Legitimate paired peer completes mutual Noise_IK handshake
let dogfood = DogfoodPlatform()
let winClient = WinBridgeClient("win-peer-b", "DP-1", kpPeerB, kpHost.PublicKey, 1920, 1080, 100, dogfood)
let initMsg =
    match winClient.BeginHandshake("legit-1") with
    | Result.Ok m -> m
    | Result.Error e -> failwith e

let respMsg =
    match acceptNoiseInitiation bridge initMsg with
    | Result.Ok (pid, r) when peerIdEquals pid peerB -> r
    | other -> failwithf "acceptNoiseInitiation failed: %A" other

let helloEnv =
    match winClient.CompleteHandshake(respMsg) with
    | Result.Ok pkt -> pkt
    | Result.Error e -> failwith e

check "WinBridgeClient connected after Noise_IK" winClient.IsConnected
checkEq "HandshakesAccepted = 1" 1L bridge.Telemetry.HandshakesAccepted

// 1c. Tampered ciphertext & header & replay attacks on live Noise channel
let tamperedHello = Array.copy helloEnv
tamperedHello.[tamperedHello.Length - 1] <- tamperedHello.[tamperedHello.Length - 1] ^^^ 0x40uy
check "Tampered Noise envelope rejected fail-closed" (isErr (handleEncryptedPeerPacket bridge peerB tamperedHello))
checkEq "RejectedCryptoPackets = 1" 1L bridge.Telemetry.RejectedCryptoPackets

let tamperedHdrHello = Array.copy helloEnv
tamperedHdrHello.[6] <- tamperedHdrHello.[6] ^^^ 0x03uy // tamper direction byte in AD
check "Tampered envelope header (AD) rejected fail-closed" (isErr (handleEncryptedPeerPacket bridge peerB tamperedHdrHello))
checkEq "RejectedCryptoPackets = 2" 2L bridge.Telemetry.RejectedCryptoPackets

// Deliver legitimate helloEnv -> receive encrypted PeerHelloAck
let helloAckEnv =
    match handleEncryptedPeerPacket bridge peerB helloEnv with
    | Result.Ok (Some ack) -> ack
    | other -> failwithf "Expected PeerHelloAck, got %A" other

// Replaying helloEnv MUST be rejected fail-closed!
check "Replayed Noise packet rejected fail-closed" (isErr (handleEncryptedPeerPacket bridge peerB helloEnv))
checkEq "RejectedReplayPackets = 1" 1L bridge.Telemetry.RejectedReplayPackets

// Client processes PeerHelloAck
check "Client accepts encrypted PeerHelloAck" (
    match winClient.HandleEncryptedHostPacket(helloAckEnv) with
    | Result.Ok None -> true
    | _ -> false)

// ============================================================================
// Suite 2: Seamless Barrier Edge Warp, Keyboard/Pointer Routing & Escape Chord
// ============================================================================
printfn "--- Suite 2: Barrier Cursor Warp, Keyboard Routing, Escape Chord & Edge Return ---"

// Temporarily unplug physical DP-1 so Monitor B is strictly the active VirtualRemoteOutput("win-peer-b")
check "Unplug physical DP-1 for Barrier test" (onPhysicalOutputHotUnplug dispMgr "DP-1")
drainBridgeActions dispMgr |> ignore

// Position pointer near Monitor A right edge, then cross into VirtualRemoteOutput(peerB)
dispMgr.PointerX <- 1915
dispMgr.PointerY <- 540
dispMgr.FocusMode <- LocalPhysical monA.Id

let focusAfterCross = moveLocalPointer dispMgr 10 0 0u 100u
check "Pointer warped onto VirtualRemoteOutput(peerB)" (
    match focusAfterCross with
    | RemoteVirtual (p, oid) -> peerIdEquals p peerB && outputIdEquals oid monBVirt.Id
    | _ -> false)
checkEq "BarrierWarpsToRemote = 1" 1L dispMgr.Telemetry.BarrierWarpsToRemote

// Flush BarrierEnter -> client receives cursor warp
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
check "WinBridgeClient entered Barrier mode" winClient.BarrierActive
check "Dogfood cursor warped on BarrierEnter" (dogfood.CursorHistory.Count >= 1)

// Move pointer and type a key while focused on Windows -> routed encrypted over Noise
moveLocalPointer dispMgr 40 20 1u 110u |> ignore
sendLocalKey dispMgr 0x04u true 0u 120u |> ignore // HID 'A'
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
checkEq "Dogfood received remote keystroke" 1 dogfood.KeyHistory.Count
checkEq "Dogfood cursor updated to (41, 560)" (41, 560) winClient.CursorPosition

// Strict escape chord (Ctrl+Alt+Escape) MUST return focus locally & NEVER forward key to Windows!
let keysBeforeEsc = dogfood.KeyHistory.Count
let focusAfterEsc = sendLocalKey dispMgr KEY_ESCAPE true (MOD_CTRL ||| MOD_ALT) 130u
check "Escape chord returned focus to physical Monitor A" (
    match focusAfterEsc with
    | LocalPhysical oid -> outputIdEquals oid monA.Id
    | _ -> false)
checkEq "EscapeChordReturns = 1" 1L dispMgr.Telemetry.EscapeChordReturns
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
check "WinBridgeClient left Barrier mode after escape chord" (not winClient.BarrierActive)
checkEq "Escape chord was NEVER leaked to Windows KeyHistory" keysBeforeEsc dogfood.KeyHistory.Count

// Foreign / unfocused EdgeReturn while focus is already local MUST be rejected!
let badEdgePkt =
    match winClient.SendEdgeReturn(Left, 540, 140u) with
    | Result.Ok p -> p
    | Result.Error e -> failwith e
check "Unfocused EdgeReturn rejected fail-closed" (isErr (handleEncryptedPeerPacket bridge peerB badEdgePkt))
checkEq "RejectedForeignEdgeReturn = 1" 1L dispMgr.Telemetry.RejectedForeignEdgeReturn

// Warp back onto VirtualRemoteOutput(peerB), then return smoothly via Windows EdgeReturn(Left)
dispMgr.PointerX <- 1915
dispMgr.PointerY <- 600
moveLocalPointer dispMgr 12 0 0u 150u |> ignore
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
check "WinBridgeClient re-entered Barrier mode" winClient.BarrierActive

let goodEdgePkt =
    match winClient.SendEdgeReturn(Left, 600, 160u) with
    | Result.Ok p -> p
    | Result.Error e -> failwith e
check "Focused EdgeReturn accepted" (
    match handleEncryptedPeerPacket bridge peerB goodEdgePkt with
    | Result.Ok None -> true
    | _ -> false)
check "Focus smoothly returned to Monitor A via EdgeReturn" (
    match dispMgr.FocusMode with
    | LocalPhysical oid -> outputIdEquals oid monA.Id
    | _ -> false)
checkEq "Pointer X returned to Monitor A right edge" 1918 dispMgr.PointerX
checkEq "Pointer Y preserved on EdgeReturn" 600 dispMgr.PointerY

// ============================================================================
// Suite 3: Zero-Trust Gesture-Drag Authorization & Input Confinement
// ============================================================================
printfn "--- Suite 3: Zero-Trust Gesture-Drag Authorization & Input Confinement ---"

let rootComp =
    match createRootCompositor { MaxSurfaces = 16; MaxPixels = 3840L * 2160L; ForcedBadge = None; AllowOverlays = true } (fun _ -> ()) (fun _ -> ()) with
    | CompositorResult.Ok c -> c
    | CompositorResult.Err e -> failwithf "createRootCompositor: %A" e

let surfApp, hostApp = match createSurface rootComp with CompositorResult.Ok x -> x | CompositorResult.Err e -> failwithf "%A" e
let surfPriv, hostPriv = match createSurface rootComp with CompositorResult.Ok x -> x | CompositorResult.Err e -> failwithf "%A" e
let surfPbox, hostPbox = match createSurface rootComp with CompositorResult.Ok x -> x | CompositorResult.Err e -> failwithf "%A" e

let winApp = createWindow dispMgr "RBT Code" "rbt.code" monA.Id { X = 100; Y = 100; W = 900; H = 620 } (Some hostApp) false
let winPrivate = createWindow dispMgr "Password Vault" "rbt.vault" monA.Id { X = 220; Y = 180; W = 720; H = 500 } (Some hostPriv) false
let winPowerbox = createWindow dispMgr "Powerbox Grant" "rbt.powerbox" monA.Id { X = 400; Y = 260; W = 500; H = 300 } (Some hostPbox) true

// Zero ambient exposure check
check "WinApp AuthorizedPeers starts empty" (peerSetIsEmpty winApp.AuthorizedPeers)
check "WinPrivate AuthorizedPeers starts empty" (peerSetIsEmpty winPrivate.AuthorizedPeers)
check "WinPowerbox AuthorizedPeers starts empty" (peerSetIsEmpty winPowerbox.AuthorizedPeers)

// Remote peer CANNOT request authorization
check "Remote peer authorization request rejected fail-closed" (isErr (rejectRemoteAuthorizationRequest dispMgr peerB winPrivate.Id))
checkEq "RejectedRemoteAuthAttempts = 1" 1L dispMgr.Telemetry.RejectedRemoteAuthAttempts

// Unauthorized window MUST NEVER be encoded or transmitted (0 frames, 0 bytes!)
let bytesBeforeBlocked = (Option.get (findPeerSession bridge peerB)).BytesEncryptedSent
let encBeforeBlocked = (telemetrySnapshot codecBroker).FramesEncoded
check "Encoding unauthorized WinPrivate blocked fail-closed" (
    isErr (encodeAndSealWindowFrame bridge peerB winPrivate.Id (fullDamage 720 500) 1000UL true))
checkEq "0 VideoCodec frames encoded for unauthorized WinPrivate" encBeforeBlocked (telemetrySnapshot codecBroker).FramesEncoded
checkEq "0 encrypted bytes sent for unauthorized WinPrivate" bytesBeforeBlocked (Option.get (findPeerSession bridge peerB)).BytesEncryptedSent
checkEq "BlockedUnauthorizedFrames = 1" 1L bridge.Telemetry.BlockedUnauthorizedFrames

// Powerbox/system window CANNOT be dragged onto VirtualRemoteOutput even with trusted seat!
check "Powerbox drag onto VirtualRemoteOutput blocked" (isErr (dragWindowWithSeat dispMgr seatToken winPowerbox.Id 2100 200))
checkEq "RejectedPowerboxDragAttempts = 1" 1L dispMgr.Telemetry.RejectedPowerboxDragAttempts
check "WinPowerbox AuthorizedPeers remains empty" (peerSetIsEmpty winPowerbox.AuthorizedPeers)

// Trusted compositor gesture drags WinApp onto VirtualRemoteOutput(peerB)
check "Trusted drag authorizes WinApp for PeerB" (
    match dragWindowWithSeat dispMgr seatToken winApp.Id 2040 120 with
    | Result.Ok oid -> outputIdEquals oid monBVirt.Id
    | Result.Error _ -> false)
check "WinApp is now authorized for PeerB" (isWindowAuthorizedForPeer dispMgr winApp.Id peerB)
check "WinPrivate is STILL NOT authorized for PeerB" (not (isWindowAuthorizedForPeer dispMgr winPrivate.Id peerB))
checkEq "TrustedDragAuthorizations = 1" 1L dispMgr.Telemetry.TrustedDragAuthorizations

// Flush WindowMap -> rbt-win-bridge creates rootless HWND + mfplat decoder + d3d11 swapchain
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
checkEq "WinBridgeClient mapped 1 rootless window (WinApp)" 1 winClient.MappedWindowCount
check "WinApp mapped on DogfoodPlatform" (dogfood.TryGetWindow(windowIdValue winApp.Id).IsSome)
check "WinPrivate NOT mapped on DogfoodPlatform" (dogfood.TryGetWindow(windowIdValue winPrivate.Id).IsNone)

// Authorized remote input to WinApp succeeds and reaches WinApp's SurfaceCap!
let sendClientMsg (m: PeerToHostMsg) =
    match winClient.SendPeerMsg(m) with
    | Result.Ok pkt -> handleEncryptedPeerPacket bridge peerB pkt
    | Result.Error e -> Result.Error e

check "Remote Pointer to authorized WinApp accepted" (
    match sendClientMsg (WindowPointer (windowIdValue winApp.Id, winApp.Generation, 150, 220, 1u, 200u)) with
    | Result.Ok None -> true | _ -> false)
check "Remote Key to authorized WinApp accepted" (
    match sendClientMsg (WindowKey (windowIdValue winApp.Id, winApp.Generation, 0x05u, true, 0u, 210u)) with
    | Result.Ok None -> true | _ -> false)
check "Remote Resize to authorized WinApp accepted" (
    match sendClientMsg (WindowResizeRequest (windowIdValue winApp.Id, winApp.Generation, 960, 640)) with
    | Result.Ok None -> true | _ -> false)

let appEvents = drainSurfaceEvents surfApp
checkEq "WinApp SurfaceCap received 3 scoped events" 3 appEvents.Length

// Confine attacks: ALL MUST BE REJECTED FAIL-CLOSED with 0 side effects!
check "Remote Pointer to unauthorized WinPrivate rejected" (isErr (sendClientMsg (WindowPointer (windowIdValue winPrivate.Id, winPrivate.Generation, 10, 10, 1u, 220u))))
check "Remote Key to unauthorized WinPrivate rejected" (isErr (sendClientMsg (WindowKey (windowIdValue winPrivate.Id, winPrivate.Generation, 0x04u, true, 0u, 221u))))
check "Remote Close to unauthorized WinPrivate rejected" (isErr (sendClientMsg (WindowCloseRequest (windowIdValue winPrivate.Id, winPrivate.Generation))))
checkEq "WinPrivate SurfaceCap received ZERO events" 0 (drainSurfaceEvents surfPriv).Length

check "Remote input to WinPowerbox rejected" (isErr (sendClientMsg (WindowPointer (windowIdValue winPowerbox.Id, winPowerbox.Generation, 20, 20, 1u, 222u))))
check "Remote PowerboxSpoofAttempt rejected" (isErr (sendClientMsg (PowerboxSpoofAttempt (1u, windowIdValue winPowerbox.Id))))
checkEq "WinPowerbox SurfaceCap received ZERO events" 0 (drainSurfaceEvents surfPbox).Length

check "Remote stale-generation input to WinApp rejected" (isErr (sendClientMsg (WindowKey (windowIdValue winApp.Id, winApp.Generation + 99L, 0x04u, true, 0u, 223u))))
check "Remote reserved global hotkey (Super+L) on WinApp rejected" (isErr (sendClientMsg (WindowKey (windowIdValue winApp.Id, winApp.Generation, KEY_L, true, MOD_SUPER, 224u))))
check "Remote reserved global hotkey (Ctrl+Alt+Del) on WinApp rejected" (isErr (sendClientMsg (WindowKey (windowIdValue winApp.Id, winApp.Generation, KEY_DELETE, true, MOD_CTRL ||| MOD_ALT, 225u))))
check "Remote GlobalHotkeyAttempt rejected" (isErr (sendClientMsg (GlobalHotkeyAttempt (KEY_TAB, MOD_ALT))))
checkEq "WinApp received ZERO events from blocked global hotkeys/stale gen" 0 (drainSurfaceEvents surfApp).Length

// Clipboard: ambient request MUST be rejected; explicit one-shot paste grant succeeds ONCE!
check "Ambient ClipboardPasteRequest rejected fail-closed" (isErr (sendClientMsg (ClipboardPasteRequest (windowIdValue winApp.Id, winApp.Generation))))
checkEq "RejectedAmbientClipboard >= 1" true (bridge.Telemetry.RejectedAmbientClipboard >= 1L)

let pasteData = [| byte 'h'; byte 'e'; byte 'l'; byte 'l'; byte 'o' |]
check "Explicit host grantOneShotPaste succeeds for authorized WinApp" (
    match grantOneShotPaste bridge seatToken peerB winApp.Id "text/plain" pasteData with
    | Result.Ok _ -> true | Result.Error _ -> false)
check "Explicit host grantOneShotPaste rejected for unauthorized WinPrivate" (
    isErr (grantOneShotPaste bridge seatToken peerB winPrivate.Id "text/plain" pasteData))

let pasteReply =
    match sendClientMsg (ClipboardPasteRequest (windowIdValue winApp.Id, winApp.Generation)) with
    | Result.Ok (Some pkt) -> pkt
    | other -> failwithf "Expected ClipboardPasteGrant packet, got %A" other
check "WinBridgeClient receives explicit ClipboardPasteGrant" (
    match winClient.HandleEncryptedHostPacket(pasteReply) with
    | Result.Ok None -> dogfood.PasteHistory.Count = 1
    | _ -> false)
check "Second ClipboardPasteRequest without new grant rejected fail-closed" (
    isErr (sendClientMsg (ClipboardPasteRequest (windowIdValue winApp.Id, winApp.Generation))))

// ============================================================================
// Suite 4: DP <-> HDMI Physical-Monitor Input-Switch Handoff
// ============================================================================
printfn "--- Suite 4: DP <-> HDMI Physical-Monitor Input-Switch Handoff ---"

// First switch Monitor B back to physical DP-1 (RBT-OS owns both monitors physically!)
check "Reconnect physical DP-1 (Monitor B now on RBT-OS DP)" (onPhysicalOutputHotPlug dispMgr "DP-1")
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
check "WinApp returned locally to physical DP-1" (outputIdEquals winApp.CurrentOutput monBPhys.Id)
checkEq "WinBridgeClient has 0 mapped windows while DP-1 is local" 0 winClient.MappedWindowCount
checkEq "Dogfood has 0 live windows while DP-1 is local" 0 dogfood.LiveWindowCount

// Place BOTH WinApp (authorized for PeerB) and WinPrivate (NEVER authorized for PeerB)
// onto physical Monitor B (DP-1) at exact known geometries!
let appSlotGeom = { X = 2040; Y = 120; W = 900; H = 620 }
let privSlotGeom = { X = 2180; Y = 240; W = 720; H = 500 }
winApp.Geometry <- appSlotGeom
winApp.CurrentOutput <- monBPhys.Id
winPrivate.Geometry <- privSlotGeom
winPrivate.CurrentOutput <- monBPhys.Id

// NOW: User presses hardware input-switch button on Monitor B (DP -> HDMI Windows)!
// Physical DP-1 hot-unplugs while paired VirtualRemoteOutput(peerB, Some "DP-1") is active!
check "Monitor B DP-1 hot-unplug triggers slot handoff to PeerB" (onPhysicalOutputHotUnplug dispMgr "DP-1")
let handoffActions = flushCompositorActions bridge
deliverAllToClient winClient bridge peerB handoffActions

// Verify WinApp (authorized) stayed seamlessly at EXACT geometry on VirtualRemoteOutput(peerB)!
check "Handoff: WinApp stayed on VirtualRemoteOutput(peerB)" (outputIdEquals winApp.CurrentOutput monBVirt.Id)
checkEq "Handoff: WinApp exact geometry preserved" appSlotGeom winApp.Geometry
check "Handoff: WinApp rootlessly mapped on WinBridgeClient" (winClient.TryGetMappedWindow(windowIdValue winApp.Id).IsSome)
checkEq "Handoff: WinApp geometry on Windows matches exact slot" (Some (2040, 120, 900, 620)) (
    winClient.TryGetMappedWindow(windowIdValue winApp.Id) |> Option.map (fun w -> w.X, w.Y, w.W, w.H))

// Verify WinPrivate (unauthorized) evacuated safely onto physical Monitor A with 0 leaks!
check "Handoff: WinPrivate evacuated safely to physical Monitor A" (outputIdEquals winPrivate.CurrentOutput monA.Id)
check "Handoff: WinPrivate X inside Monitor A [0..1920)" (winPrivate.Geometry.X >= 0 && winPrivate.Geometry.X + winPrivate.Geometry.W <= 1920)
check "Handoff: WinPrivate NEVER mapped on WinBridgeClient (0 leaked metadata!)" (winClient.TryGetMappedWindow(windowIdValue winPrivate.Id).IsNone)
check "Handoff: WinPrivate encode still blocked (0 frames!)" (
    isErr (encodeAndSealWindowFrame bridge peerB winPrivate.Id (fullDamage 720 500) 2000UL true))

// ============================================================================
// Suite 5: Full Zero-Copy Loopback Pipeline (VideoCodec/1 -> Noise -> mfplat/d3d11)
//          + Live Revocation (0 Leaks!) + Replug Return
// ============================================================================
printfn "--- Suite 5: Zero-Copy VideoCodec/1 -> Noise -> mfplat/d3d11 & Live Revocation ---"

// Encode Keyframe (Frame 1) for authorized WinApp via Wave M6 VideoCodec/1 (0 copies!)
let frm1Env =
    match encodeAndSealWindowFrame bridge peerB winApp.Id (fullDamage 900 620) 10000UL true with
    | Result.Ok (Some pkt) -> pkt
    | other -> failwithf "Expected Frame 1, got %A" other

// Empty damage frame MUST be skipped cleanly (no redundant encode!)
check "Zero-damage frame skipped cleanly" (
    match encodeAndSealWindowFrame bridge peerB winApp.Id { X = 0; Y = 0; W = 0; H = 0 } 30000UL false with
    | Result.Ok None -> true
    | _ -> false)

// Too-soon frame (< MinFrameIntervalUs = 8000us) MUST be paced/skipped!
check "Paced frame (< MinFrameIntervalUs) skipped cleanly" (
    match encodeAndSealWindowFrame bridge peerB winApp.Id { X = 10; Y = 10; W = 64; H = 64 } 12000UL false with
    | Result.Ok None -> true
    | _ -> false)

// Dirty-rect delta frame (Frame 2) after interval encodes & seals cleanly!
let frm2Env =
    match encodeAndSealWindowFrame bridge peerB winApp.Id { X = 32; Y = 48; W = 256; H = 128 } 26666UL false with
    | Result.Ok (Some pkt) -> pkt
    | other -> failwithf "Expected Frame 2, got %A" other

// Verify Wave M6 VideoCodecSvc zero-copy invariant!
let codecStats = telemetrySnapshot codecBroker
checkEq "VideoCodec/1 BitstreamCopies = 0" 0L codecStats.BitstreamCopies
checkEq "VideoCodec/1 PixelCopies = 0" 0L codecStats.PixelCopies
checkEq "VideoCodec/1 FramesEncoded = 2" 2L codecStats.FramesEncoded

// Deliver Frame 1 & Frame 2 through Noise decrypt -> Dogfood mfplat decode -> d3d11 present -> WindowFrameAck!
deliverAllToClient winClient bridge peerB [ (peerB, frm1Env); (peerB, frm2Env) ]
checkEq "Dogfood mfplat/d3d11 presented 2 frames" 2 dogfood.PresentedFrames.Count
check "Frame 1 presented as keyframe (H264)" (dogfood.PresentedFrames.[0].IsKeyframe && dogfood.PresentedFrames.[0].Codec = CodecH264)
check "Frame 2 presented as dirty-rect delta (32,48,256x128)" (
    let f2 = dogfood.PresentedFrames.[1]
    not f2.IsKeyframe && f2.DamageX = 32 && f2.DamageY = 48 && f2.DamageW = 256 && f2.DamageH = 128)

// Verify monitor replug back to DP-1 restores WinApp AND WinPrivate seamlessly to local DP-1!
check "Monitor B DP-1 hot-plug restores local physical display" (onPhysicalOutputHotPlug dispMgr "DP-1")
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
check "Replug: WinApp returned locally to physical DP-1" (outputIdEquals winApp.CurrentOutput monBPhys.Id)
checkEq "Replug: WinApp preserved exact geometry" appSlotGeom winApp.Geometry
check "Replug: WinPrivate restored locally to physical DP-1" (outputIdEquals winPrivate.CurrentOutput monBPhys.Id)
checkEq "Replug: WinPrivate preserved exact geometry" privSlotGeom winPrivate.Geometry
checkEq "Replug: WinBridgeClient has 0 remote windows" 0 winClient.MappedWindowCount

// Re-unplug DP-1 so Monitor B is VirtualRemoteOutput(peerB) again
check "Unplug DP-1 again before single-window & live peer revocation tests" (onPhysicalOutputHotUnplug dispMgr "DP-1")
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)

// Test single-window revocation (`revokeWindowFromPeer`) while peer remains active
let surfApp2, hostApp2 = match createSurface rootComp with CompositorResult.Ok x -> x | CompositorResult.Err e -> failwithf "%A" e
let winApp2 = createWindow dispMgr "RBT Notes" "rbt.notes" monA.Id { X = 120; Y = 140; W = 640; H = 480 } (Some hostApp2) false
check "Trusted drag authorizes WinApp2 for PeerB" (
    match dragWindowWithSeat dispMgr seatToken winApp2.Id 2300 200 with
    | Result.Ok oid -> outputIdEquals oid monBVirt.Id
    | Result.Error _ -> false)
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
checkEq "WinBridgeClient mapped 2 windows (WinApp + WinApp2)" 2 winClient.MappedWindowCount

check "Single-window revokeWindowFromPeer(WinApp2) succeeds" (revokeWindowFromPeer dispMgr winApp2.Id peerB)
deliverAllToClient winClient bridge peerB (flushCompositorActions bridge)
check "WinApp2 snapped back to physical Monitor A" (outputIdEquals winApp2.CurrentOutput monA.Id)
check "WinApp2 no longer authorized for PeerB" (not (isWindowAuthorizedForPeer dispMgr winApp2.Id peerB))
check "WinApp2 unmapped from Windows client" (winClient.TryGetMappedWindow(windowIdValue winApp2.Id).IsNone)
check "WinApp remains mapped & authorized on PeerB after WinApp2 revoke" (
    isWindowMappedOnPeer dispMgr winApp.Id peerB && winClient.TryGetMappedWindow(windowIdValue winApp.Id).IsSome)
checkEq "WindowRevocations = 1" 1L dispMgr.Telemetry.WindowRevocations

// Now test LIVE revokePeerSession (0 leaks!)
checkEq "1 active stream before revokePeerSession" 1 (activeStreamCount bridge)
checkEq "1 live HWND on Windows before revokePeerSession" 1 dogfood.LiveWindowCount
checkEq "1 live mfplat/d3d11 presenter before revokePeerSession" 1 dogfood.LivePresenterCount

let revokePktOpt = revokePeerSession bridge peerB
check "revokePeerSession emitted sealed PeerRevoke packet" revokePktOpt.IsSome
checkEq "0 active bridge streams after revokePeerSession" 0 (activeStreamCount bridge)
checkEq "0 leaked VideoCodec/1 off-heap buffers after revoke" 0 (activeBufferCount codecBroker)
checkEq "0 leaked VideoCodec/1 DPB leases after revoke" 0 (activeLeasedSurfaces codecBroker)
check "WinApp snapped safely back to physical Monitor A on revoke" (outputIdEquals winApp.CurrentOutput monA.Id)
check "WinApp AuthorizedPeers stripped of PeerB on revoke" (not (isWindowAuthorizedForPeer dispMgr winApp.Id peerB))

// Deliver PeerRevoke to rbt-win-bridge -> verifies 0 leaked HWNDs & 0 leaked mfplat/d3d11 presenters!
match revokePktOpt with
| Some rp ->
    check "WinBridgeClient processed PeerRevoke cleanly" (
        match winClient.HandleEncryptedHostPacket(rp) with
        | Result.Ok None -> true | _ -> false)
| None -> ()

check "WinBridgeClient marked revoked" winClient.IsRevoked
checkEq "0 live Windows HWNDs after revoke" 0 dogfood.LiveWindowCount
checkEq "0 live mfplat/d3d11 presenters after revoke" 0 dogfood.LivePresenterCount
check "Post-revocation host packet send rejected fail-closed" (
    isErr (encodeAndSealWindowFrame bridge peerB winApp.Id (fullDamage 900 620) 90000UL true))

// Suite 6: Order-Independent DP-1 Unplug BEFORE Virtual Peer Activation
printfn "--- Suite 6: Reverse-Order DP Unplug -> Delayed Virtual Peer Activation ---"
let struct (mgr2, seat2) = createDisplayManager 0x55AA55AAL
let m2A = addPhysicalOutput mgr2 "HDMI-1" { X = 0; Y = 0; W = 1920; H = 1080; DpiScalePct = 100 }
let m2B = addPhysicalOutput mgr2 "DP-1" { X = 1920; Y = 0; W = 1920; H = 1080; DpiScalePct = 100 }
let p2 = PeerId "win-delayed"
let m2V = addVirtualRemoteOutput mgr2 p2 (Some "DP-1") { X = 1920; Y = 0; W = 1920; H = 1080; DpiScalePct = 100 } false
// Step 0: User previously switched Monitor B to Windows, dragged w2Auth onto p2 to authorize it,
// then switched back to physical DP-1 and disconnected Windows (m2V inactive).
m2B.Connected <- false; m2B.Active <- false
activateVirtualOutput mgr2 p2 |> ignore
let w2Auth = createWindow mgr2 "Authorized App" "rbt.auth" m2A.Id { X = 50; Y = 50; W = 800; H = 600 } None false
let w2Priv = createWindow mgr2 "Secret App" "rbt.secret" m2A.Id { X = 200; Y = 160; W = 600; H = 400 } None false
check "Reverse-order: drag authorizes w2Auth onto VirtualRemoteOutput(p2)" (
    match dragWindowWithSeat mgr2 seat2 w2Auth.Id 2010 110 with
    | Result.Ok oid -> outputIdEquals oid m2V.Id
    | _ -> false)
check "Reverse-order: w2Auth now has p2 in AuthorizedPeers" (isWindowAuthorizedForPeer mgr2 w2Auth.Id p2)
// Switch back to physical DP-1, place w2Priv on DP-1 too, and mark virtual peer disconnected
onPhysicalOutputHotPlug mgr2 "DP-1" |> ignore
w2Priv.CurrentOutput <- m2B.Id
w2Priv.Geometry <- { X = 2100; Y = 160; W = 600; H = 400 }
m2V.Connected <- false
m2V.Active <- false
drainBridgeActions mgr2 |> ignore

// Step 1: Physical DP-1 unplugs FIRST (before Windows connects) -> both evacuate safely to Monitor A
check "Reverse-order: DP-1 hot-unplug before peer activation" (onPhysicalOutputHotUnplug mgr2 "DP-1")
check "Reverse-order: w2Auth evacuated temporarily to Monitor A" (outputIdEquals w2Auth.CurrentOutput m2A.Id)
check "Reverse-order: w2Priv evacuated safely to Monitor A" (outputIdEquals w2Priv.CurrentOutput m2A.Id)
// Step 2: Paired Windows peer now activates on slot DP-1 -> ONLY w2Auth restores to exact (2010,110,800,600) on virtual peer; w2Priv stays on Monitor A!
check "Reverse-order: activateVirtualOutput restores authorized window only" (activateVirtualOutput mgr2 p2)
check "Reverse-order: w2Auth restored onto VirtualRemoteOutput(p2)" (outputIdEquals w2Auth.CurrentOutput m2V.Id)
checkEq "Reverse-order: w2Auth exact geometry restored" { X = 2010; Y = 110; W = 800; H = 600 } w2Auth.Geometry
check "Reverse-order: w2Auth mapped on p2" (isWindowMappedOnPeer mgr2 w2Auth.Id p2)
check "Reverse-order: w2Priv stayed safely on physical Monitor A (0 exposure!)" (outputIdEquals w2Priv.CurrentOutput m2A.Id && w2Priv.RemoteMappedPeer.IsNone)

// Summary + Security Telemetry Report
printfn ""
printfn "=== COMPOSITOR-VIRTUAL-DISPLAY-BARRIER TELEMETRY ==="
printfn "  VideoCodec/1: framesEncoded=%d bsCopies=%d pxCopies=%d activeBufs=%d activeLeases=%d"
    codecStats.FramesEncoded codecStats.BitstreamCopies codecStats.PixelCopies
    (activeBufferCount codecBroker) (activeLeasedSurfaces codecBroker)
printfn "  Bridge Crypto: accepted=%d rejectedUntrusted=%d rejectedInvalid=%d rejectedCrypto=%d rejectedReplay=%d"
    bridge.Telemetry.HandshakesAccepted bridge.Telemetry.HandshakesRejectedUntrusted
    bridge.Telemetry.HandshakesRejectedInvalid bridge.Telemetry.RejectedCryptoPackets
    bridge.Telemetry.RejectedReplayPackets
printfn "  Bridge Stream: encodedFrames=%d skippedUnchanged=%d blockedUnauth=%d pasteGrants=%d rejectedClipboard=%d teardowns=%d"
    bridge.Telemetry.EncodedWindowFrames bridge.Telemetry.SkippedUnchangedFrames
    bridge.Telemetry.BlockedUnauthorizedFrames bridge.Telemetry.PasteGrantsDelivered
    bridge.Telemetry.RejectedAmbientClipboard bridge.Telemetry.ActiveStreamTeardowns
printfn "  Display Barrier: warpsToRemote=%d returnsToLocal=%d escapeChord=%d dragAuths=%d"
    dispMgr.Telemetry.BarrierWarpsToRemote dispMgr.Telemetry.BarrierReturnsToLocal
    dispMgr.Telemetry.EscapeChordReturns dispMgr.Telemetry.TrustedDragAuthorizations
printfn "  Display Handoff: authStayed=%d unauthEvacuated=%d returnedLocal=%d peerRevocations=%d"
    dispMgr.Telemetry.HandoffAuthorizedStayed dispMgr.Telemetry.HandoffUnauthorizedEvacuated
    dispMgr.Telemetry.HandoffReturnedToLocalOutput dispMgr.Telemetry.PeerRevocations
printfn "  Display Security Blocks: remoteAuth=%d pboxDrag=%d unauthWinInput=%d staleGen=%d globalHotkeys=%d pboxSpoofs=%d foreignEdge=%d"
    dispMgr.Telemetry.RejectedRemoteAuthAttempts dispMgr.Telemetry.RejectedPowerboxDragAttempts
    dispMgr.Telemetry.RejectedUnauthorizedWindowInput dispMgr.Telemetry.RejectedStaleGenerationInput
    dispMgr.Telemetry.RejectedGlobalHotkeys dispMgr.Telemetry.RejectedPowerboxSpoofs
    dispMgr.Telemetry.RejectedForeignEdgeReturn
printfn ""
printfn "RESULT: %d passed, %d failed" passed failed
if failed > 0 then exit 1
