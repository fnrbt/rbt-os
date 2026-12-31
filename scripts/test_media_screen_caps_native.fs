/// Native freestanding x86_64 test executable for rbtc --run.
/// Compiles and executes Screen/1, Camera/1 (UVC 1.5), and Mic/1 (HDA ISD)
/// directly on native x86_64 via rbtc --run --define ADDR64 --define RBT --define HOST_TEST.
module TestMediaScreenCapsNative

open ScreenCaptureWire
open ScreenCaptureSvc
open MediaCaptureWire
open Uvc
open HdaCapture
open MediaCaptureSvc

let private checkBit (bit: int) (cond: bool) (mask: int) : int =
    if cond then mask else mask ||| (1 <<< bit)

let private regionAllZero (kva: KPtr) (len: int) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < len do
        if kRd8 kva (i * 1<bytes>) <> 0 then ok <- false
        i <- i + 1
    ok

let main (bufBase: int64) : int =
    let mutable failMask = 0
    // Align bump allocator to 4096 bytes inside the rbtc --buffer arena
    let mutable arenaNext = (bufBase + 4095L) &&& ~~~4095L
    let allocAligned (bytes: int) : KPtr =
        let sz = (int64 bytes + 4095L) &&& ~~~4095L
        let p = kptrOf arenaNext
        arenaNext <- arenaNext + sz
        kZero p (int sz * 1<bytes>)
        p

    // ---- 1. Screen/1 native verification ----
    let struct (screenSvc, screenAuth) = ScreenCaptureSvc.createService 0x12345678L true
    let struct (_otherSvc, badAuth) = ScreenCaptureSvc.createService 0x99999999L false
    let winAKva = allocAligned 4096
    let winBKva = allocAligned 4096
    let ringAKva = allocAligned 4096
    let winAPaddr = paddrOfKva winAKva
    let winBPaddr = paddrOfKva winBKva
    let ringAPaddr = paddrOfKva ringAKva

    failMask <- checkBit 0 (registerWindow screenSvc 10 100 64 64 256 FMT_XRGB8888 winAPaddr winAKva) failMask
    failMask <- checkBit 1 (registerWindow screenSvc 20 200 64 64 256 FMT_XRGB8888 winBPaddr winBKva) failMask
    failMask <- checkBit 2 (not (ScreenCaptureSvc.isCaptureActive ())) failMask

    let ambientDenied =
        match requestAmbientCapture screenSvc 300 (WindowSurface 10) with
        | CaptureErr CaptureDeniedAmbient -> true
        | _ -> false
    failMask <- checkBit 3 ambientDenied failMask

    let foreignDenied =
        match mintGrant screenSvc badAuth 300 (WindowSurface 10) ringAKva ringAPaddr 16 with
        | CaptureErr CaptureDeniedAmbient -> true
        | _ -> false
    failMask <- checkBit 4 foreignDenied failMask

    match mintGrant screenSvc screenAuth 300 (WindowSurface 10) ringAKva ringAPaddr 16 with
    | CaptureErr _ -> failMask <- failMask ||| (1 <<< 5)
    | CaptureOk grant ->
        failMask <- checkBit 5 (ScreenCaptureSvc.isCaptureActive ()) failMask
        // Sibling window B must NOT leak to window A
        let leakCount = publishWindowFrame screenSvc 20 winBPaddr winBKva 64 64 256 FMT_XRGB8888 100L
        failMask <- checkBit 6 (leakCount = 0) failMask
        // 100 frames zero-copy
        let mutable ok100 = true
        for f = 1 to 100 do
            let marker = 0x55000000 ||| f
            kWr32 winAKva 0<bytes> marker
            if publishWindowFrame screenSvc 10 winAPaddr winAKva 64 64 256 FMT_XRGB8888 (int64 f * 1000L) <> 1 then
                ok100 <- false
            match acquireFrame screenSvc grant with
            | CaptureOk lease ->
                if lease.Paddr <> winAPaddr || lease.Kva <> winAKva || lease.Seq <> int64 f || kRd32 lease.Kva 0<bytes> <> marker then
                    ok100 <- false
            | CaptureErr _ -> ok100 <- false
        failMask <- checkBit 7 (ok100 && pixelCopyCount screenSvc = 0L) failMask
        failMask <- checkBit 8 (revokeCapture screenSvc screenAuth grant.GrantId && not (ScreenCaptureSvc.isCaptureActive ())) failMask
        let revokedClosed =
            match acquireFrame screenSvc grant with
            | CaptureErr CaptureRevoked -> true
            | _ -> false
        failMask <- checkBit 9 (revokedClosed && regionAllZero (kAdd ringAKva (SCREEN_RING_HEADER_BYTES * 1<bytes>)) (16 * SCREEN_RING_SLOT_BYTES)) failMask

    // ---- 2. Camera/1 UVC 1.5 probe/commit + payload header + zero-copy ring ----
    let probeBuf = allocAligned 4096
    let req = defaultStreamControl 1 2 333333 614400 3072
    let encLen = encodeProbeCommit probeBuf 0x0150 req
    let decOk =
        encLen = 48 &&
        match decodeProbeCommit probeBuf 0x0150 48 with
        | Some d -> d.FormatIndex = 1 && d.FrameIndex = 2 && d.FrameInterval = 333333 && d.MaxVideoFrameSize = 614400 && d.MaxPayloadTransferSize = 3072
        | None -> false
    failMask <- checkBit 10 decOk failMask

    let struct (mediaBroker, mediaAuth) = MediaCaptureSvc.createBroker 0xABCDEF01L true
    let camPipeBytes = cameraPipeTotalBytes 2 4096
    let camPipeKva = allocAligned camPipeBytes
    let camPipePaddr = paddrOfKva camPipeKva
    match mintCameraGrant mediaBroker mediaAuth 400 0 VIDEO_FMT_YUY2 16 16 30 camPipeKva camPipePaddr 2 4096 with
    | MediaErr _ -> failMask <- failMask ||| (1 <<< 11)
    | MediaOk camGrant ->
        failMask <- checkBit 11 (MediaCaptureSvc.isCameraActive ()) failMask
        let pkt = allocAligned 4096
        // Packet 1 (FID=0, PTS=777, payload 128B)
        kWr8 pkt 0<bytes> 12
        kWr8 pkt 1<bytes> (UVC_HDR_PTS ||| UVC_HDR_SCR ||| UVC_HDR_EOH)
        kWr32 pkt 2<bytes> 777
        kWr32 pkt 6<bytes> 888
        kWr16 pkt 10<bytes> 1
        kWr32 pkt 12<bytes> 0x13579BDF
        let _ = ingestCameraPacket mediaBroker camGrant.GrantId pkt 140
        // Packet 2 (FID=0, EOF, payload 128B)
        kWr8 pkt 1<bytes> (UVC_HDR_EOF ||| UVC_HDR_PTS ||| UVC_HDR_SCR ||| UVC_HDR_EOH)
        kWr32 pkt 12<bytes> 0x2468ACE0
        let done1 = ingestCameraPacket mediaBroker camGrant.GrantId pkt 140
        // Packet 3 (FID=1, ERR -> must be dropped)
        kWr8 pkt 1<bytes> (UVC_HDR_FID ||| UVC_HDR_EOF ||| UVC_HDR_ERR ||| UVC_HDR_EOH)
        let doneErr = ingestCameraPacket mediaBroker camGrant.GrantId pkt 140
        let frameOk =
            done1 && not doneErr &&
            match consumeCameraFrame mediaBroker camGrant with
            | MediaOk slot -> slot.PayloadBytes = 256 && slot.Pts = 777L && kRd32 slot.DataKva 0<bytes> = 0x13579BDF && kRd32 slot.DataKva 128<bytes> = 0x2468ACE0
            | MediaErr _ -> false
        let struct (doneCnt, errCnt, interCopies) = cameraAssemblerStats mediaBroker camGrant.GrantId
        failMask <- checkBit 12 (frameOk && doneCnt = 1L && errCnt = 1L && interCopies = 0L) failMask
        failMask <- checkBit 13 (revokeCamera mediaBroker mediaAuth camGrant.GrantId && not (MediaCaptureSvc.isCameraActive ())) failMask
        failMask <- checkBit 14 (regionAllZero (kAdd camPipeKva (cameraPipePayloadBaseOffset 2 * 1<bytes>)) (2 * 4096)) failMask

    // ---- 3. Mic/1 HDA ISD BDL + SD_LPIB wrap-around + zeroization ----
    // Use a scratch page as simulated HDA MMIO registers (plain RAM behaves as RW registers;
    // populate GCAP = ISS=2, OSS=2, 64OK=1 at +0x00).
    let fakeBarKva = allocAligned 4096
    kWr16 fakeBarKva 0<bytes> 0x2201
    let fakeBar = mmioOf (int64 fakeBarKva)
    let bdlKva = allocAligned 4096
    let bdlPaddr = paddrOfKva bdlKva
    let micPipeKva = allocAligned (micPipeTotalBytes 8192)
    let micPipePaddr = paddrOfKva micPipeKva

    match mintMicGrant mediaBroker mediaAuth 500 0 AUDIO_FMT_PCM16_STEREO_48K fakeBar 0 1 bdlKva bdlPaddr micPipeKva micPipePaddr 2 4096 with
    | MediaErr _ -> failMask <- failMask ||| (1 <<< 15)
    | MediaOk micGrant ->
        failMask <- checkBit 15 (MediaCaptureSvc.isMicActive ()) failMask
        // Verify BDL points directly at shared PCM ring pages
        let struct (dma0, len0, ioc0) = readBdlEntry bdlKva 0
        let struct (dma1, len1, ioc1) = readBdlEntry bdlKva 1
        let want0 = dmaOfPaddr (micPipeDataPaddr micPipePaddr)
        let want1 = dmaAdd want0 4096L<bytes>
        failMask <- checkBit 16 (dmaRaw dma0 = dmaRaw want0 && len0 = 4096 && ioc0 = 1 && dmaRaw dma1 = dmaRaw want1 && len1 = 4096 && ioc1 = 1) failMask
        // Simulate DMA writes into shared PCM ring + advance SD_LPIB to 6144 then wrap to 2048
        let dataKva = micPipeDataKva micPipeKva
        kWr32 dataKva 0<bytes> 0x11112222
        kWr32 dataKva 6144<bytes> 0x33334444
        regWr32 (isdRegBase fakeBar 0) sdRegLpib 6144
        let d1 = pollMicCapture mediaBroker micGrant.GrantId
        let slice1Ok =
            match peekMicAudio mediaBroker micGrant with
            | MediaOk sl -> sl.LengthBytes = 6144 && kRd32 sl.DataKva 0<bytes> = 0x11112222
            | MediaErr _ -> false
        let _ = advanceMicRead mediaBroker micGrant 6144
        // Wrap around: 6144 -> 8192 -> 2048 (delta = 4096)
        kWr32 dataKva 0<bytes> 0x55556666
        regWr32 (isdRegBase fakeBar 0) sdRegLpib 2048
        let d2 = pollMicCapture mediaBroker micGrant.GrantId
        let struct (totBytes, wraps, copies) = micStreamStats mediaBroker micGrant.GrantId
        failMask <- checkBit 17 (d1 = 6144 && slice1Ok && d2 = 4096 && totBytes = 10240L && wraps = 1L && copies = 0L) failMask
        // Revoke mic -> DMA stop + BDL & PCM ring zeroized + indicator off
        failMask <- checkBit 18 (revokeMic mediaBroker mediaAuth micGrant.GrantId && not (MediaCaptureSvc.isMicActive ())) failMask
        failMask <- checkBit 19 (regRd8 (isdRegBase fakeBar 0) sdRegCtl = 0 && regionAllZero bdlKva 32 && regionAllZero dataKva 8192) failMask

    // Return 0 on complete pass, or non-zero failure bitmask
    failMask
