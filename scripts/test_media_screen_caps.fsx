// dotnet fsi -d:HOST_TEST scripts/test_media_screen_caps.fsx
// Comprehensive verification of Screen/1, Camera/1 (USB UVC 1.5), and Mic/1 (Intel HDA ISD):
//   - Powerbox-only grant minting (ambient capture denied, forged grants rejected)
//   - Window-scoped isolation (cannot read sibling windows)
//   - Zero pixel copies across 100 captured Screen/1 frames
//   - Unspoofable recording / camera / mic indicator state transitions
//   - Real USB UVC 1.5 descriptor tree parsing (IAD + VC + VS YUY2/NV12/MJPEG + Frame + Alt)
//   - UVC 1.0/1.1/1.5 VS_PROBE / VS_COMMIT negotiation round-trip (26/34/48 bytes)
//   - Multi-packet UVC isoch payload reassembly (FID toggle + EOF + ERR drop) directly into shared ring (0 intermediate copies)
//   - Real Intel HDA ISD register + 128-byte-aligned BDL setup pointing directly at shared PCM ring
//   - SD_LPIB-driven zero-copy PCM capture across wrap-around (0 PCM copies)
//   - Instant fail-closed revocation + DMA stop + shared ring zeroization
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
#load "../lib/protocols/ScreenCaptureWire.fs"
#load "../services/graphics/ScreenCaptureSvc.fs"
#load "../lib/protocols/MediaCaptureWire.fs"
#load "../drivers/usb/uvc.fs"
#load "../drivers/audio/hda_capture.fs"
#load "../services/media/MediaCaptureSvc.fs"

open System
open HostLayer
open ScreenCaptureWire
open ScreenCaptureSvc
open MediaCaptureWire
open Uvc
open HdaCapture
open MediaCaptureSvc

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let allocZeroed (bytes: int) : struct (PAddr * KPtr) =
    let p = HostMem.allocPhys (int64 bytes)
    let k = HostMem.physToKva p
    kZero (kptrOf k) (bytes * 1<bytes>)
    struct (paddrOf p, kptrOf k)

let allZero (kva: KPtr) (bytes: int) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < bytes do
        if kRd8 kva (i * 1<bytes>) <> 0 then ok <- false
        i <- i + 1
    ok

// ============================================================================
// Simulated Intel HDA Controller MMIO Device (IIoWindow)
// Models GCAP, GCTL, INTCTL, INTSTS, and ISD0..ISD3 (SD_CTL/STS/LPIB/CBL/LVI/FMT/BDPL/BDPU)
// ============================================================================
type FakeHdaController(iss: int, oss: int, supports64: bool) =
    let gcap = ((oss &&& 0xF) <<< 12) ||| ((iss &&& 0xF) <<< 8) ||| (if supports64 then 1 else 0)
    let mutable intctl = 0
    let mutable intsts = 0
    let sdCtl = Array.zeroCreate<int> 16
    let sdCtl2 = Array.zeroCreate<int> 16
    let sdSts = Array.zeroCreate<int> 16
    let sdLpib = Array.zeroCreate<int> 16
    let sdCbl = Array.zeroCreate<int> 16
    let sdLvi = Array.zeroCreate<int> 16
    let sdFmt = Array.zeroCreate<int> 16
    let sdBdpl = Array.zeroCreate<int> 16
    let sdBdpu = Array.zeroCreate<int> 16

    member _.IntCtl = intctl
    member _.IsRunning idx = (sdCtl.[idx] &&& SD_CTL_RUN) <> 0
    member _.Ctl idx = sdCtl.[idx]
    member _.Ctl2 idx = sdCtl2.[idx]
    member _.Cbl idx = sdCbl.[idx]
    member _.Lvi idx = sdLvi.[idx]
    member _.Fmt idx = sdFmt.[idx]
    member _.BdlDma idx = (int64 (uint32 sdBdpl.[idx])) ||| ((int64 (uint32 sdBdpu.[idx])) <<< 32)
    member _.Lpib idx = sdLpib.[idx]

    /// Simulate HDA hardware DMA writing `byteCount` PCM bytes directly through
    /// the programmed BDL into guest physical RAM, updating SD_LPIB and BCIS.
    member this.DmaWriteSamples(idx: int, byteCount: int, fillByte: int -> byte) =
        if not (this.IsRunning idx) then failwith "DMA attempted while ISD RUN=0"
        let cbl = sdCbl.[idx]
        let entries = sdLvi.[idx] + 1
        let bdlPhys = HostMem.dmaToPhys (this.BdlDma idx)
        let bdlKva = kptrOf (HostMem.physToKva bdlPhys)
        let mutable pos = sdLpib.[idx]
        for n = 0 to byteCount - 1 do
            let cur = (pos + n) % cbl
            // Locate BDL entry covering `cur`.
            let mutable acc = 0
            let mutable e = 0
            let mutable found = false
            while e < entries && not found do
                let struct (dmaAddr, len, _ioc) = readBdlEntry bdlKva e
                if cur >= acc && cur < acc + len then
                    let p = HostMem.dmaToPhys (dmaRaw dmaAddr) + int64 (cur - acc)
                    HostMem.writePhys p 1 (int64 (fillByte n)) (HostMem.physToKva p)
                    found <- true
                else
                    acc <- acc + len
                    e <- e + 1
            if not found then failwithf "BDL did not cover offset %d" cur
        sdLpib.[idx] <- (pos + byteCount) % cbl
        sdSts.[idx] <- sdSts.[idx] ||| SD_STS_BCIS
        intsts <- intsts ||| (1 <<< idx)

    interface IIoWindow with
        member _.Read(off, width) =
            let o = int off
            if o = 0x00 then int64 gcap
            elif o = 0x08 then 1L
            elif o = 0x20 then int64 intctl
            elif o = 0x24 then int64 intsts
            elif o >= 0x80 && o < 0x80 + 16 * 0x20 then
                let idx = (o - 0x80) / 0x20
                let reg = (o - 0x80) % 0x20
                match reg, width with
                | 0x00, 1 -> int64 (sdCtl.[idx] &&& 0xFF)
                | 0x02, 1 -> int64 (sdCtl2.[idx] &&& 0xFF)
                | 0x03, 1 -> int64 (sdSts.[idx] &&& 0xFF)
                | 0x04, 4 -> int64 sdLpib.[idx]
                | 0x08, 4 -> int64 sdCbl.[idx]
                | 0x0C, 2 -> int64 sdLvi.[idx]
                | 0x12, 2 -> int64 sdFmt.[idx]
                | 0x18, 4 -> int64 sdBdpl.[idx]
                | 0x1C, 4 -> int64 sdBdpu.[idx]
                | _ -> 0L
            else 0L

        member _.Write(off, width, value) =
            let o = int off
            let v = int value
            if o = 0x20 then intctl <- v
            elif o >= 0x80 && o < 0x80 + 16 * 0x20 then
                let idx = (o - 0x80) / 0x20
                let reg = (o - 0x80) % 0x20
                match reg, width with
                | 0x00, 1 ->
                    sdCtl.[idx] <- v &&& 0xFF
                    if (v &&& SD_CTL_SRST) <> 0 then
                        sdLpib.[idx] <- 0
                        sdSts.[idx] <- 0
                | 0x02, 1 -> sdCtl2.[idx] <- v &&& 0xFF
                | 0x03, 1 -> sdSts.[idx] <- sdSts.[idx] &&& ~~~(v &&& 0x1C)
                | 0x08, 4 -> sdCbl.[idx] <- v
                | 0x0C, 2 -> sdLvi.[idx] <- v &&& 0xFFFF
                | 0x12, 2 -> sdFmt.[idx] <- v &&& 0xFFFF
                | 0x18, 4 -> sdBdpl.[idx] <- v
                | 0x1C, 4 -> sdBdpu.[idx] <- v
                | _ -> ()

// ============================================================================
// PART 1: Screen/1 — Powerbox-Gated Zero-Copy Screen & Window Capture
// ============================================================================
HostMem.reset ()
let struct (screenSvc, screenAuth) = ScreenCaptureSvc.createService 0xCAFE1234L true
let struct (otherSvc, foreignAuth) = ScreenCaptureSvc.createService 0xDEAD9999L false

// Register 1 output and 2 sibling windows with distinct physical backing surfaces
let struct (outPaddr, outKva) = allocZeroed (128 * 64 * 4)
let struct (winAPaddr, winAKva) = allocZeroed (64 * 64 * 4)
let struct (winBPaddr, winBKva) = allocZeroed (64 * 64 * 4)
kWr32 outKva 0<bytes> 0x11223344
kWr32 winAKva 0<bytes> 0xAABBCCDD
kWr32 winBKva 0<bytes> 0x55667788

check "screen: register output 0" (registerOutput screenSvc 0 128 64 (128 * 4) FMT_XRGB8888 outPaddr outKva)
check "screen: register window A (id=101)" (registerWindow screenSvc 101 2001 64 64 (64 * 4) FMT_ARGB8888 winAPaddr winAKva)
check "screen: register window B (id=102)" (registerWindow screenSvc 102 2002 64 64 (64 * 4) FMT_ARGB8888 winBPaddr winBKva)

// Indicator must start OFF
check "screen: indicator initially inactive" (not (ScreenCaptureSvc.isCaptureActive ()))
check "screen: summary initially empty" ((ScreenCaptureSvc.activeCaptureSummary ()).ActiveCount = 0)

// 1a. Ambient capture & foreign Powerbox authority must FAIL CLOSED
let struct (ringOutPaddr, ringOutKva) = allocZeroed (ScreenCaptureWire.ringTotalBytes 16)
let struct (ringWinAPaddr, ringWinAKva) = allocZeroed (ScreenCaptureWire.ringTotalBytes 16)

match requestAmbientCapture screenSvc 3001 (EntireOutput 0) with
| CaptureErr CaptureDeniedAmbient -> check "screen: ambient output capture denied" true
| _ -> check "screen: ambient output capture denied" false

match mintGrant screenSvc foreignAuth 3001 (WindowSurface 101) ringWinAKva ringWinAPaddr 16 with
| CaptureErr CaptureDeniedAmbient -> check "screen: foreign Powerbox authority rejected" true
| _ -> check "screen: foreign Powerbox authority rejected" false

check "screen: indicator still inactive after denied requests" (not (ScreenCaptureSvc.isCaptureActive ()))

// 1b. Trusted Powerbox mints window-scoped grant for WindowSurface 101
let winAGrant =
    match mintGrant screenSvc screenAuth 3001 (WindowSurface 101) ringWinAKva ringWinAPaddr 16 with
    | CaptureOk g -> check "screen: Powerbox mints WindowSurface(101) grant" true; g
    | CaptureErr _ -> failwith "mintGrant WindowSurface(101) failed"

check "screen: indicator active immediately after mint" (ScreenCaptureSvc.isCaptureActive ())
let sum1 = ScreenCaptureSvc.activeCaptureSummary ()
check "screen: indicator summary reports 1 window capture" (sum1.ActiveCount = 1 && sum1.WindowCount = 1 && sum1.OutputCount = 0 && sum1.Label = "REC Window")

// 1c. Window-scoped isolation: publishing sibling Window B (102) or Output 0 must NOT leak to Window A grant
let pubB = publishWindowFrame screenSvc 102 winBPaddr winBKva 64 64 (64 * 4) FMT_ARGB8888 1000L
let pubOut = publishOutputFrame screenSvc 0 outPaddr outKva 128 64 (128 * 4) FMT_XRGB8888 1001L
check "screen: sibling window B does not deliver to window A grant" (pubB = 0)
check "screen: output 0 does not deliver to window A grant" (pubOut = 0)
match acquireFrame screenSvc winAGrant with
| CaptureErr CaptureRingEmpty -> check "screen: window A ring stays empty on sibling/output publish" true
| _ -> check "screen: window A ring stays empty on sibling/output publish" false

// Forged grant pointing to window B using window A's token must be rejected
let forgedWinB = { winAGrant with Target = WindowSurface 102 }
match acquireFrame screenSvc forgedWinB with
| CaptureErr CaptureBadGrant -> check "screen: forged target escalation to sibling window B rejected" true
| _ -> check "screen: forged target escalation to sibling window B rejected" false

// 1d. Zero-copy capture across 100 frames (0 pixel copies, exact Paddr/Kva identity)
let mutable all100Ok = true
for f = 1 to 100 do
    let marker = 0x70000000 ||| f
    kWr32 winAKva 4<bytes> marker
    let delivered = publishWindowFrame screenSvc 101 winAPaddr winAKva 64 64 (64 * 4) FMT_ARGB8888 (int64 f * 16666666L)
    if delivered <> 1 then all100Ok <- false
    match acquireFrame screenSvc winAGrant with
    | CaptureOk lease ->
        let pixelSeen = kRd32 lease.Kva 4<bytes>
        if lease.Paddr <> winAPaddr || lease.Kva <> winAKva || lease.Seq <> int64 f ||
           lease.Width <> 64 || lease.Height <> 64 || pixelSeen <> marker then
            all100Ok <- false
    | CaptureErr _ -> all100Ok <- false

check "screen: 100 frames captured zero-copy with exact Paddr/Kva & live pixel visibility" all100Ok
check "screen: 0 pixel copies across 100 captured frames" (pixelCopyCount screenSvc = 0L && totalFramesPublished screenSvc = 100L)

// 1e. Graceful window resize updates lease dimensions & new backing surface
let struct (winAResizedPaddr, winAResizedKva) = allocZeroed (96 * 80 * 4)
kWr32 winAResizedKva 0<bytes> 0xCAFEBABE
check "screen: resize window A to 96x80" (registerWindow screenSvc 101 2001 96 80 (96 * 4) FMT_ARGB8888 winAResizedPaddr winAResizedKva)
let _ = publishWindowFrame screenSvc 101 winAResizedPaddr winAResizedKva 96 80 (96 * 4) FMT_ARGB8888 2000000000L
match acquireFrame screenSvc winAGrant with
| CaptureOk lease ->
    check "screen: post-resize lease carries 96x80 and new Paddr/Kva"
        (lease.Width = 96 && lease.Height = 80 && lease.Stride = 96 * 4 &&
         lease.Paddr = winAResizedPaddr && lease.Kva = winAResizedKva && kRd32 lease.Kva 0<bytes> = 0xCAFEBABE)
| CaptureErr _ -> check "screen: post-resize lease carries 96x80 and new Paddr/Kva" false

// 1f. Second concurrent output grant -> combined indicator ("REC Screen+Win")
let outGrant =
    match mintGrant screenSvc screenAuth 3002 (EntireOutput 0) ringOutKva ringOutPaddr 16 with
    | CaptureOk g -> check "screen: Powerbox mints EntireOutput(0) grant" true; g
    | CaptureErr _ -> failwith "mintGrant EntireOutput(0) failed"

let sum2 = ScreenCaptureSvc.activeCaptureSummary ()
check "screen: indicator summary reflects concurrent output+window" (sum2.ActiveCount = 2 && sum2.OutputCount = 1 && sum2.WindowCount = 1 && sum2.Label = "REC Screen+Win")

// Closing window A marks its grant SurfaceClosed while output grant remains active
check "screen: closeWindow(101) affects 1 grant" (closeWindow screenSvc 101 = 1)
match acquireFrame screenSvc winAGrant with
| CaptureErr CaptureSurfaceClosed -> check "screen: closed window grant returns CaptureSurfaceClosed" true
| _ -> check "screen: closed window grant returns CaptureSurfaceClosed" false
check "screen: indicator remains active while output grant is live" (ScreenCaptureSvc.isCaptureActive () && (ScreenCaptureSvc.activeCaptureSummary ()).Label = "REC Screen")

// 1g. Foreign authority cannot revoke output grant (unspoofable!)
check "screen: foreign authority cannot revoke grant" (not (revokeCapture screenSvc foreignAuth outGrant.GrantId))
check "screen: indicator still active after unauthorized revoke attempt" (ScreenCaptureSvc.isCaptureActive ())

// Publish 1 frame to output grant before revocation so ring slots contain non-zero pointers
check "screen: publish 1 frame to output grant" (publishOutputFrame screenSvc 0 outPaddr outKva 128 64 (128 * 4) FMT_XRGB8888 3000L = 1)

// Trusted Powerbox revokes output grant -> instant fail-closed + slot wipe + badge cleared!
check "screen: trusted Powerbox revokes output grant" (revokeCapture screenSvc screenAuth outGrant.GrantId)
check "screen: indicator cleared when last active grant ends" (not (ScreenCaptureSvc.isCaptureActive ()))
match acquireFrame screenSvc outGrant with
| CaptureErr CaptureRevoked -> check "screen: post-revoke acquire fails closed with CaptureRevoked" true
| _ -> check "screen: post-revoke acquire fails closed with CaptureRevoked" false
check "screen: revoked ring slot descriptors zeroized" (allZero (kAdd ringOutKva (SCREEN_RING_HEADER_BYTES * 1<bytes>)) (16 * SCREEN_RING_SLOT_BYTES))
check "screen: post-revoke publish delivers 0 frames" (publishOutputFrame screenSvc 0 outPaddr outKva 128 64 (128 * 4) FMT_XRGB8888 4000L = 0)

// ============================================================================
// PART 2: Camera/1 — Pure-F# USB UVC 1.5 Driver + Zero-Copy MediaCaptureSvc
// ============================================================================
// Build a real USB UVC 1.5 Configuration Descriptor tree in raw memory:
//   Config (9) + IAD (8) + VC Iface (9) + VC_HEADER (13, UVC 1.5) +
//   VC_INPUT_TERMINAL ITT_CAMERA (18, privacy bit set) +
//   VC_PROCESSING_UNIT (11) + VC_OUTPUT_TERMINAL TT_STREAMING (9) +
//   VS Iface alt 0 (9) + VS_INPUT_HEADER (14) +
//   VS_FORMAT_UNCOMPRESSED YUY2 (27) + VS_FRAME_UNCOMPRESSED 640x480@30 (30) +
//   VS_FORMAT_UNCOMPRESSED NV12 (27) + VS_FRAME_UNCOMPRESSED 1280x720@30 (30) +
//   VS_FORMAT_MJPEG (11) + VS_FRAME_MJPEG 1920x1080@60 (30) +
//   VS Iface alt 1 (9) + Isoch IN Endpoint 0x81 (7) + SS Companion (6)
let struct (_descPaddr, descKva) = allocZeroed 4096
let mutable dOff = 0
let emitBytes (bs: int list) =
    for b in bs do
        kWr8 descKva (dOff * 1<bytes>) (b &&& 0xFF)
        dOff <- dOff + 1
let emitU16 (v: int) = emitBytes [ v &&& 0xFF; (v >>> 8) &&& 0xFF ]
let emitU32 (v: int) = emitBytes [ v &&& 0xFF; (v >>> 8) &&& 0xFF; (v >>> 16) &&& 0xFF; (v >>> 24) &&& 0xFF ]
let emitGuid (fourcc: int) =
    emitU32 fourcc
    emitU32 0x00100000
    emitBytes [ 0x80; 0x00; 0x00; 0xAA; 0x00; 0x38; 0x9B; 0x71 ]

// Configuration descriptor (9 bytes)
emitBytes [ 9; USB_DESC_CONFIG; 0; 1; 2; 1; 0; 0x80; 250 ]
// IAD: class 0x0E Video, subclass 0x03, firstInterface=0, count=2
emitBytes [ 8; USB_DESC_IAD; 0; 2; USB_CLASS_VIDEO; UVC_SUBCLASS_INTERFACE_COLLECTION; 0; 0 ]
// VC Interface 0 alt 0
emitBytes [ 9; USB_DESC_INTERFACE; 0; 0; 1; USB_CLASS_VIDEO; UVC_SUBCLASS_VIDEOCONTROL; 0; 0 ]
// VC_HEADER (13 bytes): bcdUVC=0x0150 (UVC 1.5), clock=48MHz, bInCollection=1, baInterfaceNr[0]=1
emitBytes [ 13; USB_DESC_CS_INTERFACE; UVC_VC_HEADER ]
emitU16 0x0150
emitU16 51
emitU32 48000000
emitBytes [ 1; 1 ]
// VC_INPUT_TERMINAL (18 bytes): ID=1, ITT_CAMERA=0x0201, ctlSize=3, privacy bit 18 (byte 2 bit 2 = 0x04)
emitBytes [ 18; USB_DESC_CS_INTERFACE; UVC_VC_INPUT_TERMINAL; 1 ]
emitU16 UVC_ITT_CAMERA
emitBytes [ 0; 0; 0; 0; 0; 0; 0; 0; 3; 0x0E; 0x00; 0x04 ]
// VC_PROCESSING_UNIT (11 bytes): ID=2, src=1, maxMul=0, ctlSize=2, controls=0x03FF
emitBytes [ 11; USB_DESC_CS_INTERFACE; UVC_VC_PROCESSING_UNIT; 2; 1 ]
emitU16 0
emitBytes [ 2; 0xFF; 0x03; 0 ]
// VC_OUTPUT_TERMINAL (9 bytes): ID=3, TT_STREAMING=0x0101, assoc=0, src=2
emitBytes [ 9; USB_DESC_CS_INTERFACE; UVC_VC_OUTPUT_TERMINAL; 3 ]
emitU16 UVC_TT_STREAMING
emitBytes [ 0; 2; 0 ]
// VS Interface 1 alt 0
emitBytes [ 9; USB_DESC_INTERFACE; 1; 0; 0; USB_CLASS_VIDEO; UVC_SUBCLASS_VIDEOSTREAMING; 0; 0 ]
// VS_INPUT_HEADER (14 bytes): 3 formats, ep=0x81, termLink=3
emitBytes [ 14; USB_DESC_CS_INTERFACE; UVC_VS_INPUT_HEADER; 3; 0; 0; 0x81; 0; 3; 0; 0; 0; 1; 0 ]
// Format 1: Uncompressed YUY2 (27 bytes)
emitBytes [ 27; USB_DESC_CS_INTERFACE; UVC_VS_FORMAT_UNCOMPRESSED; 1; 1 ]
emitGuid UVC_FOURCC_YUY2
emitBytes [ 16; 1; 0; 0; 0; 0 ]
// Frame 1 for YUY2: 640x480 @ 30fps (333333 * 100ns)
emitBytes [ 30; USB_DESC_CS_INTERFACE; UVC_VS_FRAME_UNCOMPRESSED; 1; 0 ]
emitU16 640; emitU16 480
emitU32 (640 * 480 * 16 * 30); emitU32 (640 * 480 * 16 * 30)
emitU32 (640 * 480 * 2)
emitU32 333333
emitBytes [ 1 ]
emitU32 333333
// Format 2: Uncompressed NV12 (27 bytes)
emitBytes [ 27; USB_DESC_CS_INTERFACE; UVC_VS_FORMAT_UNCOMPRESSED; 2; 1 ]
emitGuid UVC_FOURCC_NV12
emitBytes [ 12; 1; 0; 0; 0; 0 ]
// Frame 1 for NV12: 1280x720 @ 30fps
emitBytes [ 30; USB_DESC_CS_INTERFACE; UVC_VS_FRAME_UNCOMPRESSED; 1; 0 ]
emitU16 1280; emitU16 720
emitU32 (1280 * 720 * 12 * 30); emitU32 (1280 * 720 * 12 * 30)
emitU32 (1280 * 720 * 3 / 2)
emitU32 333333
emitBytes [ 1 ]
emitU32 333333
// Format 3: MJPEG (11 bytes)
emitBytes [ 11; USB_DESC_CS_INTERFACE; UVC_VS_FORMAT_MJPEG; 3; 1; 0; 1; 0; 0; 0; 0 ]
// Frame 1 for MJPEG: 1920x1080 @ 60fps (166666 * 100ns)
emitBytes [ 30; USB_DESC_CS_INTERFACE; UVC_VS_FRAME_MJPEG; 1; 0 ]
emitU16 1920; emitU16 1080
emitU32 20000000; emitU32 40000000
emitU32 524288
emitU32 166666
emitBytes [ 1 ]
emitU32 166666
// VS Interface 1 alt 1 + Isoch IN Endpoint 0x81 (1024 * 3 = 3072) + SS Companion (4096)
emitBytes [ 9; USB_DESC_INTERFACE; 1; 1; 1; USB_CLASS_VIDEO; UVC_SUBCLASS_VIDEOSTREAMING; 0; 0 ]
emitBytes [ 7; USB_DESC_ENDPOINT; 0x81; 0x05; 0x00; 0x14; 1 ]
emitBytes [ 6; USB_DESC_SS_EP_COMP; 3; 0; 0x00; 0x10 ]

let devDesc = parseConfigDescriptors descKva dOff
check "uvc: descriptor tree parsed valid UVC 1.5" (devDesc.Valid && devDesc.BcdUvc = 0x0150 && devDesc.ClockFrequency = 48000000)
check "uvc: IAD parsed (class 0x0E, if0..1)" (match devDesc.Iad with Some i -> i.FirstInterface = 0 && i.InterfaceCount = 2 && i.FunctionClass = USB_CLASS_VIDEO | None -> false)
check "uvc: VC/VS interfaces & endpoint 0x81 parsed" (devDesc.VcInterface = 0 && devDesc.VsInterface = 1 && devDesc.EndpointNum = 0x81 && devDesc.TerminalLink = 3)
check "uvc: input/output terminals & privacy control parsed" (devDesc.Terminals.Length = 2 && devDesc.Terminals.[0].HasPrivacyControl && devDesc.Terminals.[1].TerminalType = UVC_TT_STREAMING)
check "uvc: processing unit parsed" (devDesc.ProcessingUnits.Length = 1 && devDesc.ProcessingUnits.[0].UnitId = 2 && devDesc.ProcessingUnits.[0].ControlsMask = 0x03FF)
check "uvc: 3 formats parsed (YUY2, NV12, MJPEG)" (devDesc.Formats.Length = 3 && devDesc.Formats.[0].Fourcc = UVC_FOURCC_YUY2 && devDesc.Formats.[1].Fourcc = UVC_FOURCC_NV12 && devDesc.Formats.[2].Fourcc = UVC_FOURCC_MJPEG)
check "uvc: 3 frames parsed with fps" (devDesc.Frames.Length = 3 && devDesc.Frames.[0].Fps = 30 && devDesc.Frames.[1].Width = 1280 && devDesc.Frames.[2].Fps = 60)
check "uvc: alt endpoint with SuperSpeed companion (4096B)" (devDesc.Alts.Length = 1 && devDesc.Alts.[0].AltSetting = 1 && devDesc.Alts.[0].MaxPacketBytes = 4096)

// 2b. VS_PROBE_CONTROL & VS_COMMIT_CONTROL encode/decode round-trip for UVC 1.0 (26B), 1.1 (34B), 1.5 (48B)
let struct (_probePaddr, probeKva) = allocZeroed 256
for (bcd, expectLen) in [ (0x0100, 26); (0x0110, 34); (0x0150, 48) ] do
    let req = { defaultStreamControl 1 1 333333 614400 3072 with Usage = 2; BitDepthLuma = 10; LayoutPerStream = 0x0102030405060708L }
    let written = encodeProbeCommit probeKva bcd req
    let decoded = decodeProbeCommit probeKva bcd written
    let ok =
        written = expectLen &&
        match decoded with
        | Some d ->
            d.FormatIndex = 1 && d.FrameIndex = 1 && d.FrameInterval = 333333 &&
            d.MaxVideoFrameSize = 614400 && d.MaxPayloadTransferSize = 3072 &&
            (bcd < 0x0110 || d.ClockFrequency = 48000000) &&
            (bcd < 0x0150 || (d.Usage = 2 && d.BitDepthLuma = 10 && d.LayoutPerStream = 0x0102030405060708L))
        | None -> false
    check (sprintf "uvc: probe/commit encode/decode round-trip bcd=0x%04X (%dB)" bcd expectLen) ok

// Full VS_PROBE (SET_CUR -> GET_CUR) + VS_COMMIT (SET_CUR) negotiation handshake
let mutable handshakeSteps = []
let mutable committedBytes = 0
let mockXfer req valW idx buf len =
    handshakeSteps <- handshakeSteps @ [ (req, valW >>> 8, idx, len) ]
    if req = UVC_REQ_GET_CUR && (valW >>> 8) = UVC_VS_PROBE_CONTROL then
        // Device narrows MaxPayloadTransferSize to 3072
        kWr32 buf 22<bytes> 3072
    elif req = UVC_REQ_SET_CUR && (valW >>> 8) = UVC_VS_COMMIT_CONTROL then
        committedBytes <- len
    0
let probeReq = defaultStreamControl 1 1 333333 (640 * 480 * 2) 4096
match negotiateProbeCommit 0x0150 1 probeReq probeKva mockXfer with
| Some neg ->
    check "uvc: VS_PROBE->VS_COMMIT negotiation succeeded (48B UVC 1.5)"
        (neg.MaxPayloadTransferSize = 3072 && committedBytes = 48 &&
         handshakeSteps = [ (UVC_REQ_SET_CUR, UVC_VS_PROBE_CONTROL, 1, 48)
                            (UVC_REQ_GET_CUR, UVC_VS_PROBE_CONTROL, 1, 48)
                            (UVC_REQ_SET_CUR, UVC_VS_COMMIT_CONTROL, 1, 48) ])
| None -> check "uvc: VS_PROBE->VS_COMMIT negotiation succeeded (48B UVC 1.5)" false

// 2c. Camera/1 Powerbox Broker + Zero-copy UVC multi-packet reassembly (FID + EOF + ERR drop)
let struct (mediaBroker, mediaAuth) = MediaCaptureSvc.createBroker 0xB007CAFEL true
let struct (_otherMedia, badMediaAuth) = MediaCaptureSvc.createBroker 0x11112222L false

check "media: camera & mic indicators initially off" (not (MediaCaptureSvc.isCameraActive ()) && not (MediaCaptureSvc.isMicActive ()))

match requestAmbientCamera mediaBroker 4001 0 with
| MediaErr MediaDeniedAmbient -> check "camera: ambient capture denied" true
| _ -> check "camera: ambient capture denied" false

let camPipeBytes = cameraPipeTotalBytes 4 4096
let struct (camPipePaddr, camPipeKva) = allocZeroed camPipeBytes

match mintCameraGrant mediaBroker badMediaAuth 4001 0 VIDEO_FMT_YUY2 32 16 30 camPipeKva camPipePaddr 4 4096 with
| MediaErr MediaDeniedAmbient -> check "camera: foreign Powerbox authority rejected" true
| _ -> check "camera: foreign Powerbox authority rejected" false

let camGrant =
    match mintCameraGrant mediaBroker mediaAuth 4001 0 VIDEO_FMT_YUY2 32 16 30 camPipeKva camPipePaddr 4 4096 with
    | MediaOk g -> check "camera: Powerbox mints Camera/1 grant" true; g
    | MediaErr _ -> failwith "mintCameraGrant failed"

check "camera: unspoofable camera indicator ON" (MediaCaptureSvc.isCameraActive () && (MediaCaptureSvc.activeMediaSummary ()).Label = "CAM")

// Helper to craft a real UVC 12-byte payload header (FID/EOF/PTS/SCR/ERR) + payload bytes
let struct (_pktPaddr, pktKva) = allocZeroed 2048
let makeUvcPacket (fid: int) (eof: bool) (err: bool) (pts: int) (scrStc: int) (scrSof: int) (payloadLen: int) (seedByte: int) =
    let flags =
        (fid &&& 1) |||
        (if eof then UVC_HDR_EOF else 0) |||
        UVC_HDR_PTS ||| UVC_HDR_SCR ||| UVC_HDR_EOH |||
        (if err then UVC_HDR_ERR else 0)
    kWr8 pktKva 0<bytes> 12
    kWr8 pktKva 1<bytes> flags
    kWr32 pktKva 2<bytes> pts
    kWr32 pktKva 6<bytes> scrStc
    kWr16 pktKva 10<bytes> scrSof
    for i = 0 to payloadLen - 1 do
        kWr8 pktKva ((12 + i) * 1<bytes>) ((seedByte + i) &&& 0xFF)
    12 + payloadLen

// Frame 1 (FID=0): 3 isoch packets (200 + 200 + 112 = 512 bytes), EOF on packet 3
let n1a = makeUvcPacket 0 false false 10000 50000 1 200 0x10
check "camera: pkt 1a buffered (not complete yet)" (not (ingestCameraPacket mediaBroker camGrant.GrantId pktKva n1a))
let n1b = makeUvcPacket 0 false false 10000 50001 2 200 0x50
check "camera: pkt 1b buffered (not complete yet)" (not (ingestCameraPacket mediaBroker camGrant.GrantId pktKva n1b))
let n1c = makeUvcPacket 0 true  false 10000 50002 3 112 0x90
check "camera: pkt 1c EOF completes Frame 1 directly in shared ring" (ingestCameraPacket mediaBroker camGrant.GrantId pktKva n1c)

// Corrupted Frame (FID=1): packet 2a ok, packet 2b has ERR bit set -> MUST be dropped!
let n2a = makeUvcPacket 1 false false 20000 60000 4 256 0xAA
check "camera: corrupted frame pkt 2a accepted before ERR" (not (ingestCameraPacket mediaBroker camGrant.GrantId pktKva n2a))
let n2b = makeUvcPacket 1 true  true  20000 60001 5 256 0xBB
check "camera: corrupted frame pkt 2b ERR drops frame cleanly" (not (ingestCameraPacket mediaBroker camGrant.GrantId pktKva n2b))

// Frame 2 (FID=0 toggled): 2 packets (300 + 212 = 512 bytes), completed by EOF
let n3a = makeUvcPacket 0 false false 30000 70000 6 300 0x21
check "camera: frame 2 pkt 3a" (not (ingestCameraPacket mediaBroker camGrant.GrantId pktKva n3a))
let n3b = makeUvcPacket 0 true  false 30000 70001 7 212 0x61
check "camera: frame 2 pkt 3b EOF completes Frame 2" (ingestCameraPacket mediaBroker camGrant.GrantId pktKva n3b)

// Consume Frame 1 & Frame 2 zero-copy directly from shared ring; verify ERR frame was skipped!
match consumeCameraFrame mediaBroker camGrant with
| MediaOk slot ->
    check "camera: Frame 1 zero-copy payload verified (512B, PTS=10000, slot 0)"
        (slot.SlotIdx = 0 && slot.PayloadBytes = 512 && slot.Seq = 1L && slot.Pts = 10000L && slot.Scr = 50000L &&
         kRd8 slot.DataKva 0<bytes> = 0x10 && kRd8 slot.DataKva 200<bytes> = 0x50 && kRd8 slot.DataKva 400<bytes> = 0x90)
| MediaErr _ -> check "camera: Frame 1 zero-copy payload verified" false

match consumeCameraFrame mediaBroker camGrant with
| MediaOk slot ->
    check "camera: Frame 2 zero-copy payload verified (512B, PTS=30000, ERR frame dropped)"
        (slot.SlotIdx = 1 && slot.PayloadBytes = 512 && slot.Seq = 2L && slot.Pts = 30000L &&
         kRd8 slot.DataKva 0<bytes> = 0x21 && kRd8 slot.DataKva 300<bytes> = 0x61)
| MediaErr _ -> check "camera: Frame 2 zero-copy payload verified" false

let struct (camDone, camErrDrops, camInterCopies) = cameraAssemblerStats mediaBroker camGrant.GrantId
check "camera: 2 frames completed, 1 ERR dropped, 0 intermediate copies" (camDone = 2L && camErrDrops = 1L && camInterCopies = 0L)

// Revoke Camera/1 -> instant fail-closed + full shared ring zeroization + indicator off
check "camera: foreign authority cannot revoke camera" (not (revokeCamera mediaBroker badMediaAuth camGrant.GrantId))
check "camera: trusted Powerbox revokes camera" (revokeCamera mediaBroker mediaAuth camGrant.GrantId)
check "camera: camera indicator OFF after revoke" (not (MediaCaptureSvc.isCameraActive ()))
match consumeCameraFrame mediaBroker camGrant with
| MediaErr MediaRevoked -> check "camera: post-revoke consume fails closed with MediaRevoked" true
| _ -> check "camera: post-revoke consume fails closed with MediaRevoked" false
let camBaseOff = cameraPipePayloadBaseOffset 4
check "camera: ALL shared video payload pages zeroized on revoke" (allZero (kAdd camPipeKva (camBaseOff * 1<bytes>)) (4 * 4096))

// ============================================================================
// PART 3: Mic/1 — Pure-F# Intel HDA ISD Driver + Zero-Copy MediaCaptureSvc
// ============================================================================
let hdaDev = FakeHdaController(iss = 4, oss = 4, supports64 = true)
let hdaBarPhys = HostMem.addWindow 0x1000L hdaDev
let hdaBar = mmioOf (HostMem.mmioMap hdaBarPhys 0x1000L)

// Ambient mic capture MUST fail closed
match requestAmbientMic mediaBroker 5001 0 with
| MediaErr MediaDeniedAmbient -> check "mic: ambient capture denied" true
| _ -> check "mic: ambient capture denied" false

// Allocate 128-byte-aligned BDL (4096B) and shared Mic/1 Rbt.Pipe (4096B hdr + 4*4096B = 16384B PCM ring)
let bdlEntries = 4
let periodBytes = 4096
let ringBytes = bdlEntries * periodBytes
let struct (bdlPaddr, bdlKva) = allocZeroed 4096
let struct (micPipePaddr, micPipeKva) = allocZeroed (micPipeTotalBytes ringBytes)

// Foreign Powerbox rejected
match mintMicGrant mediaBroker badMediaAuth 5001 0 AUDIO_FMT_PCM16_STEREO_48K hdaBar 0 2 bdlKva bdlPaddr micPipeKva micPipePaddr bdlEntries periodBytes with
| MediaErr MediaDeniedAmbient -> check "mic: foreign Powerbox authority rejected" true
| _ -> check "mic: foreign Powerbox authority rejected" false

// Trusted Powerbox mints Mic/1 grant -> configures HDA ISD0 registers + BDL pointing directly at MicPipe PCM ring!
let micGrant =
    match mintMicGrant mediaBroker mediaAuth 5001 0 AUDIO_FMT_PCM16_STEREO_48K hdaBar 0 2 bdlKva bdlPaddr micPipeKva micPipePaddr bdlEntries periodBytes with
    | MediaOk g -> check "mic: Powerbox mints Mic/1 grant & starts HDA ISD0" true; g
    | MediaErr _ -> failwith "mintMicGrant failed"

check "mic: unspoofable mic indicator ON" (MediaCaptureSvc.isMicActive () && (MediaCaptureSvc.activeMediaSummary ()).Label = "MIC")
check "mic: HDA ISD0 registers configured (RUN, CBL=16384, LVI=3, FMT=0x0011, tag=2)"
    (hdaDev.IsRunning 0 && hdaDev.Cbl 0 = 16384 && hdaDev.Lvi 0 = 3 &&
     hdaDev.Fmt 0 = HDA_FMT_48K_16BIT_STEREO && hdaDev.Ctl2 0 = (2 <<< 4) &&
     (hdaDev.BdlDma 0 &&& 127L) = 0L)

// Verify BDL entries point DIRECTLY at shared MicPipe PCM ring pages (zero-copy!)
let expectedDataDma0 = dmaOfPaddr (micPipeDataPaddr micPipePaddr)
let mutable bdlDirectOk = true
for i = 0 to bdlEntries - 1 do
    let struct (addr, len, ioc) = readBdlEntry bdlKva i
    let want = dmaAdd expectedDataDma0 (int64 i * int64 periodBytes * 1L<bytes>)
    if dmaRaw addr <> dmaRaw want || len <> periodBytes || ioc <> 1 then bdlDirectOk <- false
check "mic: all 4 BDL entries point directly at shared Rbt.Pipe PCM ring pages" bdlDirectOk

// Simulate HDA DMA capturing 3 periods (12288 bytes), then wrapping around across ring boundary (8192 bytes -> total 20480 bytes!)
hdaDev.DmaWriteSamples(0, 12288, fun i -> byte ((0x30 + i) &&& 0xFF))
let d1 = pollMicCapture mediaBroker micGrant.GrantId
check "mic: SD_LPIB poll reports 12288 newly DMA'd bytes" (d1 = 12288)

match peekMicAudio mediaBroker micGrant with
| MediaOk slice ->
    check "mic: zero-copy peek #1 sees exact 12288B at offset 0 inside shared DMA ring"
        (slice.OffsetBytes = 0 && slice.LengthBytes = 12288 &&
         slice.DataPaddr = micPipeDataPaddr micPipePaddr &&
         kRd8 slice.DataKva 0<bytes> = 0x30 && kRd8 slice.DataKva 100<bytes> = ((0x30 + 100) &&& 0xFF))
| MediaErr _ -> check "mic: zero-copy peek #1 sees exact 12288B" false

match advanceMicRead mediaBroker micGrant 12288 with
| MediaOk rpos -> check "mic: consumer advances ReadPos to 12288" (rpos = 12288L)
| MediaErr _ -> check "mic: consumer advances ReadPos to 12288" false

// Now DMA 8192 bytes across cyclic ring wrap-around (12288..16384 then 0..4096)!
hdaDev.DmaWriteSamples(0, 8192, fun i -> byte ((0xA0 + i) &&& 0xFF))
let d2 = pollMicCapture mediaBroker micGrant.GrantId
check "mic: SD_LPIB wrap-around poll reports exact 8192 bytes" (d2 = 8192 && hdaDev.Lpib 0 = 4096)

// First zero-copy slice covers tail [12288..16384) = 4096B
match peekMicAudio mediaBroker micGrant with
| MediaOk slice ->
    check "mic: wrap-around tail slice [12288..16384) zero-copy"
        (slice.OffsetBytes = 12288 && slice.LengthBytes = 4096 && kRd8 slice.DataKva 0<bytes> = 0xA0)
| MediaErr _ -> check "mic: wrap-around tail slice" false
let _ = advanceMicRead mediaBroker micGrant 4096

// Second zero-copy slice covers wrapped head [0..4096) = 4096B
match peekMicAudio mediaBroker micGrant with
| MediaOk slice ->
    check "mic: wrap-around head slice [0..4096) zero-copy"
        (slice.OffsetBytes = 0 && slice.LengthBytes = 4096 && kRd8 slice.DataKva 0<bytes> = ((0xA0 + 4096) &&& 0xFF))
| MediaErr _ -> check "mic: wrap-around head slice" false
let _ = advanceMicRead mediaBroker micGrant 4096

let struct (micBytes, micWraps, micCopies) = micStreamStats mediaBroker micGrant.GrantId
check "mic: 20480 bytes captured across 1 wrap with 0 PCM copies" (micBytes = 20480L && micWraps = 1L && micCopies = 0L)

// Revoke Mic/1 -> stops HDA ISD0 DMA, clears BDPL/CBL/LVI, zeroizes BDL & shared PCM ring, clears indicator!
check "mic: foreign authority cannot revoke mic" (not (revokeMic mediaBroker badMediaAuth micGrant.GrantId))
check "mic: trusted Powerbox revokes mic" (revokeMic mediaBroker mediaAuth micGrant.GrantId)
check "mic: HDA ISD0 DMA stopped & registers cleared" (not (hdaDev.IsRunning 0) && hdaDev.Cbl 0 = 0 && hdaDev.Lvi 0 = 0 && hdaDev.BdlDma 0 = 0L)
check "mic: mic indicator OFF after revoke" (not (MediaCaptureSvc.isMicActive ()))
check "mic: BDL zeroized on revoke" (allZero bdlKva (bdlEntries * BDL_ENTRY_BYTES))
check "mic: shared PCM ring zeroized on revoke" (allZero (micPipeDataKva micPipeKva) ringBytes)
match peekMicAudio mediaBroker micGrant with
| MediaErr MediaRevoked -> check "mic: post-revoke peek fails closed with MediaRevoked" true
| _ -> check "mic: post-revoke peek fails closed with MediaRevoked" false

printfn "=== RBT-CAPS-MEDIA FSI TEST SUMMARY: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
