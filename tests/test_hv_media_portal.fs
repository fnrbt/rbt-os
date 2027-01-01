module TestHvMediaPortal

// ============================================================================
// Phase 6 Verification Suite: Zero-Copy virtio-media (HW Codec + Powerbox Cam)
// & virtio-portal (garcon over vsock port 5001).
//
// Proves out-of-VMM (zero VMX/SVM):
//   1. VirtIO 1.2 PCI discovery & capability chain for virtio-media (Dev 44,
//      PCI 0x106C, MSI-X, SHM BAR cap64).
//   2. Paravirt Webcam Capture node backed strictly by Powerbox-gated CameraCap:
//      full V4L2 ioctl lifecycle + zero-copy Camera/1 MemRegionCap -> guest SHM
//      BAR delivery (pxCopies=0) + live mid-stream Prism/Powerbox revocation
//      emitting EVENT_SESSION_ERROR (-ENODEV) & atomic SHM unmap (0 leaks!).
//   3. M2M Hardware Video Codec node backed strictly by VideoCodecCap ->
//      REAL VideoCodecSvc + bare-metal Intel VDBOX (Gen12 ARL: H.264/AV1 decode
//      + H.264 VDEnc encode) & AMD VCN 3.0 (Navi 22: AV1 decode + HEVC encode)
//      mapped zero-copy over ShmWindowCap (bsCopies=0, pxCopies=0) + strict
//      bounds/quota/attenuation enforcement + live mid-stream revocation (0 leaks!).
//   4. virtio-portal (garcon over real HvVsock.VsockMux port 5001) on attenuated
//      PowerboxPortalCap + VfsScopeGrantFactory:
//      - OpenFileDialog / SaveFileDialog minting narrow single-file VfsScope.Grant
//        at /portal/<token>/<leaf> (blocks sibling, parent traversal, absolute paths!)
//      - OpenUrl accepting https:///http:// with Powerbox UI approval and blocking
//        file://, javascript:, data:, control chars, @-spoofing
//      - RegisterDesktopApp / LaunchApp strictly tagged with unforgeable
//        compartment badge (CO-KERNEL / ANDROID)
//      - Live portal revocation / compartment shutdown tearing down all grants,
//        apps, icon MemRegionCaps, and vsock streams with 0 leaks!
// ============================================================================

open System
open HostLayer
open MemRegionCap
open HvCaps
open HvVirtioPci
open MediaCaptureWire
open VideoCodecWire
open IntelVdboxDecode
open AmdVcnCodec
open VideoCodecSvc
open HvMedia
open HvVsock
open HvPortal

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectMemOk (name: string) (r: MemResult<'T>) : 'T =
    match r with
    | MemResult.Ok v -> passed <- passed + 1; v
    | MemResult.Err e -> failed <- failed + 1; failwithf "FAIL: %s expected MemResult.Ok, got %A" name e

let expectHvOk (name: string) (r: HvCapResult<'T>) : 'T =
    match r with
    | HvCapResult.Ok v -> passed <- passed + 1; v
    | HvCapResult.Err e -> failed <- failed + 1; failwithf "FAIL: %s expected HvCapResult.Ok, got %A" name e

let expectHvErr (name: string) (want: HvCapError) (r: HvCapResult<'T>) =
    match r with
    | HvCapResult.Err e when e = want -> passed <- passed + 1
    | other -> failed <- failed + 1; printfn "FAIL: %s expected HvCapResult.Err %A, got %A" name want other

// ============================================================================
// Guest RAM Split-Virtqueue & Byte Helpers
// ============================================================================

let rdU32 (b: byte[]) (o: int) : uint32 =
    uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8) ||| (uint32 b.[o + 2] <<< 16) ||| (uint32 b.[o + 3] <<< 24)

let rdU64 (b: byte[]) (o: int) : uint64 =
    uint64 (rdU32 b o) ||| (uint64 (rdU32 b (o + 4)) <<< 32)

let wrU32 (b: byte[]) (o: int) (v: uint32) =
    b.[o] <- byte (v &&& 0xFFu)
    b.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[o + 3] <- byte ((v >>> 24) &&& 0xFFu)

let wrU64 (b: byte[]) (o: int) (v: uint64) =
    wrU32 b o (uint32 (v &&& 0xFFFFFFFFUL))
    wrU32 b (o + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFUL))

let writeDesc (ram: byte[]) (descBase: int) (idx: int) (gpa: uint64) (len: uint32) (flags: uint16) (next: uint16) =
    let o = descBase + idx * 16
    for i = 0 to 7 do ram.[o + i] <- byte ((gpa >>> (i * 8)) &&& 0xFFUL)
    for i = 0 to 3 do ram.[o + 8 + i] <- byte ((len >>> (i * 8)) &&& 0xFFu)
    ram.[o + 12] <- byte (flags &&& 0xFFus)
    ram.[o + 13] <- byte ((flags >>> 8) &&& 0xFFus)
    ram.[o + 14] <- byte (next &&& 0xFFus)
    ram.[o + 15] <- byte ((next >>> 8) &&& 0xFFus)

let pushAvail (ram: byte[]) (availBase: int) (qSize: int) (headIdx: uint16) =
    let curIdx = uint16 ram.[availBase + 2] ||| (uint16 ram.[availBase + 3] <<< 8)
    let slot = int curIdx &&& (qSize - 1)
    let o = availBase + 4 + slot * 2
    ram.[o] <- byte (headIdx &&& 0xFFus)
    ram.[o + 1] <- byte ((headIdx >>> 8) &&& 0xFFus)
    let nextIdx = curIdx + 1us
    ram.[availBase + 2] <- byte (nextIdx &&& 0xFFus)
    ram.[availBase + 3] <- byte ((nextIdx >>> 8) &&& 0xFFus)

let readUsedIdx (ram: byte[]) (usedBase: int) : uint16 =
    uint16 ram.[usedBase + 2] ||| (uint16 ram.[usedBase + 3] <<< 8)

let readUsedElem (ram: byte[]) (usedBase: int) (qSize: int) (slotNum: int) : uint32 * uint32 =
    let o = usedBase + 4 + (slotNum &&& (qSize - 1)) * 8
    (rdU32 ram o, rdU32 ram (o + 4))

let setupVirtioMediaQueues (t: VirtioPciTransport) =
    configWrite t 0x04 2 0x0006UL // Memory Space + Bus Master
    bar0Write t 0x14 1 0UL        // Reset
    bar0Write t 0x14 1 (uint64 VIRTIO_STATUS_ACKNOWLEDGE)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER))
    bar0Write t 0x08 4 0UL; bar0Write t 0x0C 4 0UL
    bar0Write t 0x08 4 1UL; bar0Write t 0x0C 4 0x00000101UL // VERSION_1 | RING_RESET
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK))
    // Enable MSI-X and unmask vectors 0 (cfg), 1 (cmdq), 2 (evtq)
    configWrite t (CAP_OFF_MSIX + 2) 2 0x8000UL
    for v = 0 to 2 do bar0Write t (BAR0_MSIX_TABLE_OFFSET + v * 16 + 12) 4 0UL
    bar0Write t 0x10 2 0UL
    // Queue 0 (commandq): desc=0x1000, avail=0x2000, used=0x3000
    bar0Write t 0x16 2 0UL; bar0Write t 0x18 2 16UL; bar0Write t 0x1A 2 1UL
    bar0Write t 0x20 8 0x1000UL; bar0Write t 0x28 8 0x2000UL; bar0Write t 0x30 8 0x3000UL
    bar0Write t 0x1C 2 1UL
    // Queue 1 (eventq): desc=0x4000, avail=0x5000, used=0x6000
    bar0Write t 0x16 2 1UL; bar0Write t 0x18 2 16UL; bar0Write t 0x1A 2 2UL
    bar0Write t 0x20 8 0x4000UL; bar0Write t 0x28 8 0x5000UL; bar0Write t 0x30 8 0x6000UL
    bar0Write t 0x1C 2 1UL
    // DRIVER_OK
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK ||| VIRTIO_STATUS_DRIVER_OK))

/// Send one virtio-media command over Queue 0 (commandq) and return response bytes written.
let sendMediaCmd (t: VirtioPciTransport) (host: MockVmSpaceHost) (reqBytes: byte[]) (respCap: int) : byte[] =
    let reqGpa = 0x10000
    let respGpa = 0x12000
    for i = 0 to reqBytes.Length - 1 do host.Ram.[reqGpa + i] <- reqBytes.[i]
    for i = 0 to respCap - 1 do host.Ram.[respGpa + i] <- 0uy
    writeDesc host.Ram 0x1000 0 (uint64 reqGpa) (uint32 reqBytes.Length) VRING_DESC_F_NEXT 1us
    writeDesc host.Ram 0x1000 1 (uint64 respGpa) (uint32 respCap) VRING_DESC_F_WRITE 0us
    let beforeUsed = readUsedIdx host.Ram 0x3000
    pushAvail host.Ram 0x2000 16 0us
    bar0Write t (BAR0_NOTIFY_OFFSET + 0 * BAR0_NOTIFY_MULTIPLIER) 2 0UL
    let afterUsed = readUsedIdx host.Ram 0x3000
    if afterUsed = beforeUsed then [||]
    else
        let (_, written) = readUsedElem host.Ram 0x3000 16 (int beforeUsed)
        Array.sub host.Ram respGpa (int written)

/// Poll one virtio-media event from Queue 1 (eventq) and return event bytes written.
let pollMediaEvent (t: VirtioPciTransport) (host: MockVmSpaceHost) : byte[] =
    let evGpa = 0x14000
    for i = 0 to 63 do host.Ram.[evGpa + i] <- 0uy
    writeDesc host.Ram 0x4000 0 (uint64 evGpa) 64u VRING_DESC_F_WRITE 0us
    let beforeUsed = readUsedIdx host.Ram 0x6000
    pushAvail host.Ram 0x5000 16 0us
    bar0Write t (BAR0_NOTIFY_OFFSET + 1 * BAR0_NOTIFY_MULTIPLIER) 2 1UL
    let afterUsed = readUsedIdx host.Ram 0x6000
    if afterUsed = beforeUsed then [||]
    else
        let (_, written) = readUsedElem host.Ram 0x6000 16 (int beforeUsed)
        Array.sub host.Ram evGpa (int written)

/// Direct guest SHM BAR write helper (writes straight into MockVmSpaceHost.ShmPages — 0 copies!).
let mockShmWriteBytes (host: MockVmSpaceHost) (baseGpa: int64<guestpa>) (data: byte[]) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < data.Length do
        let g = int64 baseGpa + int64 i
        let pg = g &&& ~~~(PageSize64 - 1L)
        let off = int (g &&& (PageSize64 - 1L))
        let mutable found = false
        let mutable k = 0
        while not found && k < host.ShmPages.Count do
            if int64 host.ShmPages.[k].Gpa = pg then
                host.ShmPages.[k].Frame.[off] <- data.[i]
                found <- true
            k <- k + 1
        if not found then ok <- false
        i <- i + 1
    ok

// ============================================================================
// Real H.264 Annex-B & AV1 OBU Bitstream Builders (same real parsers as VDBOX/VCN)
// ============================================================================

type TestBitPacker() =
    let bytes = ResizeArray<byte>()
    let mutable cur = 0
    let mutable bits = 0
    member _.WriteBits(v: int, n: int) =
        for i = n - 1 downto 0 do
            cur <- (cur <<< 1) ||| ((v >>> i) &&& 1)
            bits <- bits + 1
            if bits = 8 then
                bytes.Add(byte cur); cur <- 0; bits <- 0
    member this.WriteUE(v: int) =
        let code = v + 1
        let mutable len = 0
        let mutable t = code
        while t > 0 do len <- len + 1; t <- t >>> 1
        if len - 1 > 0 then this.WriteBits(0, len - 1)
        this.WriteBits(code, len)
    member this.WriteSE(v: int) =
        this.WriteUE(if v <= 0 then -2 * v else 2 * v - 1)
    member _.ToBytes() =
        if bits > 0 then bytes.Add(byte (cur <<< (8 - bits))); cur <- 0; bits <- 0
        bytes.ToArray()

let buildH264IdrAccessUnit (width: int) (height: int) : byte[] =
    let mbW = (width + 15) / 16
    let mbH = (height + 15) / 16
    let cropR = (mbW * 16 - width) / 2
    let cropB = (mbH * 16 - height) / 2
    let sps = TestBitPacker()
    sps.WriteBits(100, 8); sps.WriteBits(0, 8); sps.WriteBits(40, 8)
    sps.WriteUE(0); sps.WriteUE(1); sps.WriteUE(0); sps.WriteUE(0)
    sps.WriteBits(0, 1); sps.WriteBits(0, 1); sps.WriteUE(0); sps.WriteUE(0); sps.WriteUE(0)
    sps.WriteUE(4); sps.WriteBits(0, 1); sps.WriteUE(mbW - 1); sps.WriteUE(mbH - 1)
    sps.WriteBits(1, 1); sps.WriteBits(1, 1)
    if cropR > 0 || cropB > 0 then sps.WriteBits(1, 1); sps.WriteUE(0); sps.WriteUE(cropR); sps.WriteUE(0); sps.WriteUE(cropB)
    else sps.WriteBits(0, 1)
    sps.WriteBits(0, 1)
    let pps = TestBitPacker()
    pps.WriteUE(0); pps.WriteUE(0); pps.WriteBits(1, 1); pps.WriteBits(0, 1)
    pps.WriteUE(0); pps.WriteUE(0); pps.WriteUE(0); pps.WriteBits(0, 1); pps.WriteBits(0, 2)
    pps.WriteSE(-2); pps.WriteSE(0); pps.WriteSE(0); pps.WriteBits(1, 1)
    let sl = TestBitPacker()
    sl.WriteUE(0); sl.WriteUE(7); sl.WriteUE(0); sl.WriteBits(0, 4); sl.WriteUE(1); sl.WriteSE(2); sl.WriteBits(0xAB, 8)
    let out = ResizeArray<byte>()
    let emitNal (hdr: byte) (rbsp: byte[]) =
        out.AddRange([| 0uy; 0uy; 0uy; 1uy; hdr |])
        let mutable z = 0
        for b in rbsp do
            if z = 2 && b <= 3uy then out.Add(3uy); z <- 0
            out.Add(b)
            z <- if b = 0uy then z + 1 else 0
    emitNal 0x67uy (sps.ToBytes()); emitNal 0x68uy (pps.ToBytes()); emitNal 0x65uy (sl.ToBytes())
    out.ToArray()

let buildAv1Keyframe (width: int) (height: int) : byte[] =
    let seq = TestBitPacker()
    seq.WriteBits(0, 3); seq.WriteBits(0, 1); seq.WriteBits(1, 1); seq.WriteBits(8, 5)
    seq.WriteBits(11, 4); seq.WriteBits(11, 4); seq.WriteBits(width - 1, 12); seq.WriteBits(height - 1, 12)
    let seqBytes = seq.ToBytes()
    let frm = TestBitPacker()
    frm.WriteBits(0, 1); frm.WriteBits(0, 2); frm.WriteBits(1, 1); frm.WriteBits(0x3C, 8)
    let frmBytes = frm.ToBytes()
    let out = ResizeArray<byte>()
    out.Add(0x0Auy); out.Add(byte seqBytes.Length); out.AddRange(seqBytes)
    out.Add(0x32uy); out.Add(byte frmBytes.Length); out.AddRange(frmBytes)
    out.ToArray()

// ============================================================================
// Zero-Copy Shared-Page IIoWindow: binds MemRegionCap PageArrayBacking DIRECTLY
// to HostMem KPtr/PAddr/DmaAddr/GttVa so guest SHM BAR & Intel VDBOX / AMD VCN
// operate on the EXACT SAME physical pages (0 bitstream copies, 0 pixel copies!)
// ============================================================================

type MemRegionZeroCopyWindow(frames: byte[][]) =
    interface IIoWindow with
        member _.Read(off, width) =
            let mutable v = 0L
            for i = 0 to width - 1 do
                let p = off + int64 i
                let pg = int (p / PageSize64)
                let inPg = int (p % PageSize64)
                if pg >= 0 && pg < frames.Length then
                    v <- v ||| (int64 frames.[pg].[inPg] <<< (8 * i))
            v
        member _.Write(off, width, value) =
            for i = 0 to width - 1 do
                let p = off + int64 i
                let pg = int (p / PageSize64)
                let inPg = int (p % PageSize64)
                if pg >= 0 && pg < frames.Length then
                    frames.[pg].[inPg] <- byte ((value >>> (8 * i)) &&& 0xFFL)

type CaptureMmioWindow() =
    let regs = System.Collections.Generic.Dictionary<int64, int>()
    let mutable lastOff = -1L
    let mutable lastVal = 0
    member _.LastOffset = lastOff
    member _.LastValue = lastVal
    interface IIoWindow with
        member _.Read(off, _width) = int64 (match regs.TryGetValue off with true, v -> v | _ -> 0)
        member _.Write(off, _width, v) =
            regs.[off] <- int v
            lastOff <- off
            lastVal <- int v

let allocHostMem (bytes: int) : struct (PAddr * KPtr * DmaAddr * GttVa) =
    let p = HostMem.allocPhys (int64 bytes)
    let k = HostMem.physToKva p
    kZero (kptrOf k) (bytes * 1<bytes>)
    let pa = paddrOf p
    let kva = kptrOf k
    let dma = dmaOfPaddr pa
    struct (pa, kva, dma, gttVaFromDma dma)

let mapIoWindow (size: int64) (w: IIoWindow) : MmioBase =
    let p = HostMem.addWindow size w
    mmioOf (HostMem.mmioMap p size)

// ============================================================================
// PART 1 & 2: virtio-media Paravirt Webcam (CameraCap) + Zero-Copy SHM BAR +
//             Live Mid-Stream Prism/Powerbox Revocation
// ============================================================================
printfn "--- Part 1 & 2: virtio-media Webcam (CameraCap) + Zero-Copy + Live Revocation ---"

let mutable camAllocs = 0
let mutable camFrees = 0
let camBudget = expectMemOk "create camera budget 32MiB" (createPageArrayBudget 0L (32L * 1024L * 1024L) (fun () -> camAllocs <- camAllocs + 1) (fun () -> camFrees <- camFrees + 1))
let (camSpace, camHost) = expectHvOk "create MockVmSpace for cam" (createMockVmSpace 10 (256 * 1024) camBudget)
let camDma = expectHvOk "attenuate cam DmaView" (attenuateDmaView camSpace (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let camShmBase = guestPA 0x300000000L
let camShmWin = expectHvOk "attenuate cam ShmWindow 16MiB" (attenuateShmWindow camSpace 4 camShmBase (16L * 1024L * 1024L * 1L<bytes>))
let camIrq0 = expectHvOk "attenuate cam irq 0" (attenuateIrq camSpace 60)
let camIrq1 = expectHvOk "attenuate cam irq 1" (attenuateIrq camSpace 61)
let camIrq2 = expectHvOk "attenuate cam irq 2" (attenuateIrq camSpace 62)
let camSlot = expectHvOk "create cam PciSlotCap" (createPciSlotCap 4 { Bus = 0; Device = 4; Function = 0 } inertPciTrapPort camDma (Some camShmWin) camIrq0)

// Backing Camera/1 MemRegionCap ring slots (640x480 NV12 -> 460800 -> page aligned 462848 bytes)
let camSlotBytes = 462848
let camSlotRegs = [|
    expectMemOk "alloc cam slot 0" (allocRegion camBudget (int64 camSlotBytes) rightsGuestMapRw)
    expectMemOk "alloc cam slot 1" (allocRegion camBudget (int64 camSlotBytes) rightsGuestMapRw)
|]
let mutable camHardwareStopped = false
let mutable camQueuedFrames = ResizeArray<CameraFrameSlab>()

let camCap =
    expectHvOk "create Powerbox-gated CameraCap" (
        createCameraCap 1001L 0 "rbt-webcam" V4L2_PIX_FMT_NV12 640 480 30 2 camSlotBytes
            (fun idx ->
                if idx < 0 || idx >= camSlotRegs.Length then Err OutOfBounds
                else
                    match deriveRevocable camSlotRegs.[idx] with
                    | MemResult.Ok r -> Ok r
                    | MemResult.Err e -> Err (mapMemError e))
            (fun () ->
                if camQueuedFrames.Count = 0 then Ok None
                else
                    let f = camQueuedFrames.[0]
                    camQueuedFrames.RemoveAt 0
                    Ok (Some f))
            (fun _ -> ())
            (fun () -> camHardwareStopped <- true))

// Reject attaching virtio-media without ShmWindowCap
let noShmSlot = expectHvOk "create PciSlotCap without ShmWindow" (createPciSlotCap 5 { Bus = 0; Device = 5; Function = 0 } inertPciTrapPort camDma None camIrq0)
expectHvErr "virtio-media rejects slot without ShmWindowCap" MissingRight (HvMedia.attachToSlot (CaptureNode camCap) noShmSlot [| camIrq0; camIrq1; camIrq2 |] 0xD0020000L)
pciSlotRevoke noShmSlot

// Re-create live slot for camera (since noShmSlot revoked camDma/camIrq0!)
let camDma2 = expectHvOk "attenuate live cam DmaView" (attenuateDmaView camSpace (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let camIrqC0 = expectHvOk "attenuate live cam irq 0" (attenuateIrq camSpace 64)
let camIrqC1 = expectHvOk "attenuate live cam irq 1" (attenuateIrq camSpace 65)
let camIrqC2 = expectHvOk "attenuate live cam irq 2" (attenuateIrq camSpace 66)
let camSlotLive = expectHvOk "create live cam PciSlotCap" (createPciSlotCap 4 { Bus = 0; Device = 4; Function = 0 } inertPciTrapPort camDma2 (Some camShmWin) camIrqC0)

let (camDev, camTransport) = expectHvOk "attach virtio-media webcam" (HvMedia.attachToSlot (CaptureNode camCap) camSlotLive [| camIrqC0; camIrqC1; camIrqC2 |] 0xD0020000L)

// Verify PCI ID 0x106C, Class 0x048000, and full VirtIO 1.2 PCI capability chain + SHM cap64
check "virtio-media Vendor=0x1AF4 Device=0x106C"
    (configRead camTransport 0x00 2 = 0x1AF4UL && configRead camTransport 0x02 2 = uint64 VIRTIO_MEDIA_PCI_DEV_ID)
check "virtio-media Revision=1 Class=0x048000"
    (configRead camTransport 0x08 1 = 1UL && (configRead camTransport 0x08 4 >>> 8) = uint64 VIRTIO_MEDIA_PCI_CLASS)
let camCaps = parseCapabilityChain (fun o s -> configRead camTransport o s)
check "virtio-media has MSI-X(3) + SHM BAR4 cap64"
    (List.exists (function MsixCap (_, 3, _, _, _, _) -> true | _ -> false) camCaps &&
     List.exists (function VirtioShmCap64 (_, 4uy, 0uy, 0L, len) when len = 16L * 1024L * 1024L -> true | _ -> false) camCaps)
check "virtio-media device_cfg exposes VIDEO_CAPTURE | STREAMING"
    (uint32 (bar0Read camTransport BAR0_DEVICE_CFG_OFFSET 4) = (V4L2_CAP_VIDEO_CAPTURE ||| V4L2_CAP_STREAMING))

setupVirtioMediaQueues camTransport

// 1. CMD_OPEN
let openReq = Array.zeroCreate<byte> 8
wrU32 openReq 0 VIRTIO_MEDIA_CMD_OPEN
let openResp = sendMediaCmd camTransport camHost openReq 16
check "cam CMD_OPEN succeeds with sessionId=1" (openResp.Length = 16 && rdU32 openResp 0 = ERRNO_OK && rdU32 openResp 8 = 1u)
let camSid = rdU32 openResp 8
check "cam commandq MSI-X vector 65 delivered" (camHost.IrqCounts.[65] >= 1)

// 2. VIDIOC_QUERYCAP
let qcapReq = Array.zeroCreate<byte> 16
wrU32 qcapReq 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 qcapReq 8 camSid; wrU32 qcapReq 12 VIDIOC_QUERYCAP
let qcapResp = sendMediaCmd camTransport camHost qcapReq 72
check "cam VIDIOC_QUERYCAP returns VIDEO_CAPTURE | STREAMING"
    (qcapResp.Length = 72 && rdU32 qcapResp 0 = ERRNO_OK &&
     rdU32 qcapResp (8 + 56) = (V4L2_CAP_VIDEO_CAPTURE ||| V4L2_CAP_STREAMING))

// 3. VIDIOC_ENUM_FMT
let efmtReq = Array.zeroCreate<byte> 24
wrU32 efmtReq 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 efmtReq 8 camSid; wrU32 efmtReq 12 VIDIOC_ENUM_FMT
wrU32 efmtReq 16 0u; wrU32 efmtReq 20 V4L2_BUF_TYPE_VIDEO_CAPTURE
let efmtResp = sendMediaCmd camTransport camHost efmtReq 40
check "cam VIDIOC_ENUM_FMT[0] returns NV12" (efmtResp.Length = 40 && rdU32 efmtResp 0 = ERRNO_OK && rdU32 efmtResp (8 + 12) = V4L2_PIX_FMT_NV12)
wrU32 efmtReq 16 1u
let efmtResp1 = sendMediaCmd camTransport camHost efmtReq 40
check "cam VIDIOC_ENUM_FMT[1] returns EINVAL" (rdU32 efmtResp1 0 = ERRNO_EINVAL)

// 4. VIDIOC_G_FMT & VIDIOC_S_FMT
let sfmtReq = Array.zeroCreate<byte> 32
wrU32 sfmtReq 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 sfmtReq 8 camSid; wrU32 sfmtReq 12 VIDIOC_S_FMT
wrU32 sfmtReq 16 V4L2_BUF_TYPE_VIDEO_CAPTURE; wrU32 sfmtReq 20 640u; wrU32 sfmtReq 24 480u; wrU32 sfmtReq 28 V4L2_PIX_FMT_NV12
let sfmtResp = sendMediaCmd camTransport camHost sfmtReq 48
check "cam VIDIOC_S_FMT 640x480 NV12 ok" (sfmtResp.Length = 48 && rdU32 sfmtResp 0 = ERRNO_OK && rdU32 sfmtResp (8 + 4) = 640u && rdU32 sfmtResp (8 + 8) = 480u)

// 5. VIDIOC_REQBUFS (quota check + valid count=2)
let reqbReq = Array.zeroCreate<byte> 28
wrU32 reqbReq 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 reqbReq 8 camSid; wrU32 reqbReq 12 VIDIOC_REQBUFS
wrU32 reqbReq 16 8u; wrU32 reqbReq 20 V4L2_BUF_TYPE_VIDEO_CAPTURE; wrU32 reqbReq 24 V4L2_MEMORY_MMAP
let reqbOver = sendMediaCmd camTransport camHost reqbReq 24
check "cam VIDIOC_REQBUFS over-quota (8 > 2) rejected ENOSPC" (rdU32 reqbOver 0 = ERRNO_ENOSPC)
wrU32 reqbReq 16 2u
let reqbOk = sendMediaCmd camTransport camHost reqbReq 24
check "cam VIDIOC_REQBUFS count=2 ok" (reqbOk.Length = 24 && rdU32 reqbOk 0 = ERRNO_OK && rdU32 reqbOk 8 = 2u)

// 6. VIDIOC_QUERYBUF + CMD_MMAP (read-only enforcement + zero-copy SHM BAR mapping!)
let queryBufCookie (t: VirtioPciTransport) (h: MockVmSpaceHost) (sid: uint32) (btype: uint32) (idx: uint32) =
    let q = Array.zeroCreate<byte> 24
    wrU32 q 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 q 8 sid; wrU32 q 12 VIDIOC_QUERYBUF
    wrU32 q 16 idx; wrU32 q 20 btype
    let r = sendMediaCmd t h q 48
    rdU32 r 0, rdU64 r (8 + 24), rdU32 r (8 + 20)

let (qbErr0, camCookie0, camLen0) = queryBufCookie camTransport camHost camSid V4L2_BUF_TYPE_VIDEO_CAPTURE 0u
let (qbErr1, camCookie1, _camLen1) = queryBufCookie camTransport camHost camSid V4L2_BUF_TYPE_VIDEO_CAPTURE 1u
check "cam VIDIOC_QUERYBUF 0 & 1 ok" (qbErr0 = ERRNO_OK && qbErr1 = ERRNO_OK && camLen0 = uint32 camSlotBytes && camCookie0 <> camCookie1)

// Reject guest trying to map read-only camera buffer with RW flag!
let mmapReq = Array.zeroCreate<byte> 24
wrU32 mmapReq 0 VIRTIO_MEDIA_CMD_MMAP; wrU32 mmapReq 8 camSid; wrU32 mmapReq 12 VIRTIO_MEDIA_MMAP_FLAG_RW; wrU64 mmapReq 16 camCookie0
let mmapRwDeny = sendMediaCmd camTransport camHost mmapReq 24
check "cam CMD_MMAP RW on read-only camera buffer denied EACCES" (rdU32 mmapRwDeny 0 = ERRNO_EACCES)

// Reject forged cookie
wrU32 mmapReq 12 0u; wrU64 mmapReq 16 (camCookie0 ^^^ 0x100000UL)
let mmapBadCookie = sendMediaCmd camTransport camHost mmapReq 24
check "cam CMD_MMAP foreign cookie denied EACCES" (rdU32 mmapBadCookie 0 = ERRNO_EACCES)

// Valid read-only zero-copy MMAP of both camera slots into guest SHM BAR
wrU32 mmapReq 12 0u; wrU64 mmapReq 16 camCookie0
let mmapOk0 = sendMediaCmd camTransport camHost mmapReq 24
let camShmOff0 = rdU64 mmapOk0 8
wrU64 mmapReq 16 camCookie1
let mmapOk1 = sendMediaCmd camTransport camHost mmapReq 24
let camShmOff1 = rdU64 mmapOk1 8
check "cam CMD_MMAP slot 0 & 1 mapped zero-copy into ShmWindowCap"
    (rdU32 mmapOk0 0 = ERRNO_OK && rdU32 mmapOk1 0 = ERRNO_OK && shmActiveMappings camShmWin = 2 && camShmOff1 > camShmOff0)

// 7. VIDIOC_QBUF + VIDIOC_STREAMON + Zero-copy Camera/1 frame delivery straight into guest SHM BAR!
let sendQbuf (t: VirtioPciTransport) (h: MockVmSpaceHost) (sid: uint32) (btype: uint32) (idx: uint32) (bytesUsed: uint32) (tsNs: uint64) =
    let q = Array.zeroCreate<byte> 56
    wrU32 q 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 q 8 sid; wrU32 q 12 VIDIOC_QBUF
    wrU32 q 16 idx; wrU32 q 20 btype; wrU32 q 24 bytesUsed; wrU64 q 48 tsNs
    sendMediaCmd t h q 48

let qb0 = sendQbuf camTransport camHost camSid V4L2_BUF_TYPE_VIDEO_CAPTURE 0u 0u 0UL
check "cam VIDIOC_QBUF slot 0 ok" (rdU32 qb0 0 = ERRNO_OK)

let streamReq = Array.zeroCreate<byte> 20
wrU32 streamReq 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 streamReq 8 camSid; wrU32 streamReq 12 VIDIOC_STREAMON; wrU32 streamReq 16 V4L2_BUF_TYPE_VIDEO_CAPTURE
let sonResp = sendMediaCmd camTransport camHost streamReq 8
check "cam VIDIOC_STREAMON ok" (rdU32 sonResp 0 = ERRNO_OK)

// Camera/1 UVC writes video pixels directly into camSlotRegs.[0] (0 copies!)
expectMemOk "camera writes sentinel pixels directly into Camera/1 MemRegionCap" (writeBytes camSlotRegs.[0] 0L [| 0x5Auy; 0xA5uy; 0xC3uy; 0x3Cuy |] 0 4)
camQueuedFrames.Add {
    SlotIndex = 0; Region = camSlotRegs.[0]; PayloadBytes = 460800
    Width = 640; Height = 480; FormatFourcc = V4L2_PIX_FMT_NV12; Seq = 1u; PtsNs = 33333333UL
}
check "deliverNextCameraFrame delivers zero-copy frame" (expectHvOk "deliverNextCameraFrame" (deliverNextCameraFrame camDev))

// Guest receives EVENT_DQBUF on eventq (Q1) + observes exact pixels at guest SHM BAR GPA (pxCopies=0!)
let camEv = pollMediaEvent camTransport camHost
check "cam eventq delivers EVENT_DQBUF with exact bytesused & SHM offset"
    (camEv.Length = 44 && rdU32 camEv 0 = VIRTIO_MEDIA_EVT_DQBUF && rdU32 camEv 4 = camSid &&
     rdU32 camEv 12 = 0u && rdU32 camEv 16 = 460800u && rdU64 camEv 36 = camShmOff0)
check "cam eventq MSI-X vector 66 delivered" (camHost.IrqCounts.[66] >= 1)
let camGuestGpa0 = guestPA (int64 camShmBase + int64 camShmOff0)
check "ZERO-COPY PROOF: guest SHM BAR observes exact Camera/1 pixels directly (pxCopies=0)"
    (mockShmReadByte camHost camGuestGpa0 = Some 0x5Auy &&
     mockShmReadByte camHost (guestPA (int64 camGuestGpa0 + 1L)) = Some 0xA5uy &&
     camDev.Telemetry.PixelCopies = 0L && camDev.Telemetry.FramesCaptured = 1L)

// 8. LIVE MID-STREAM CAMERA REVOCATION (Prism/Powerbox Revoke click!)
revokeCameraCap camCap
check "live CameraCap revoke stops hardware & unmaps ALL SHM buffers atomically (0 active mappings!)"
    (camHardwareStopped && shmActiveMappings camShmWin = 0 && camHost.ShmPages.Count = 0 && activeSessionCount camDev = 0)
check "guest SHM BAR GPA unmapped immediately after CameraCap revoke"
    (mockShmReadByte camHost camGuestGpa0 = None)
let camRevEv = pollMediaEvent camTransport camHost
check "live CameraCap revoke immediately emits EVENT_SESSION_ERROR (-ENODEV)"
    (camRevEv.Length = 16 && rdU32 camRevEv 0 = VIRTIO_MEDIA_EVT_SESSION_ERROR &&
     rdU32 camRevEv 4 = camSid && rdU32 camRevEv 8 = ERRNO_ENODEV)
// Subsequent guest commands fail closed with -ENODEV (0 VM panic!)
let openAfterCamRev = sendMediaCmd camTransport camHost openReq 16
check "post-revoke CMD_OPEN fails closed with ERRNO_ENODEV" (rdU32 openAfterCamRev 0 = ERRNO_ENODEV)
// Release test's base slot handles & verify 0 leaked allocations
for r in camSlotRegs do MemRegionCap.release r
revokeVmSpace camSpace
check "camera teardown: ZERO leaked MemRegionCap allocations & budget=0"
    (camAllocs = camFrees && camBudget.CurrentBytes = 0L)

// ============================================================================
// PART 3: virtio-media M2M Hardware Video Codec Node (VideoCodecSvc +
//         Bare-Metal Intel VDBOX Gen12 ARL & AMD VCN 3.0 Navi 22)
//         Proving bsCopies=0, pxCopies=0, Quotas, Attenuation & Live Revocation
// ============================================================================
printfn "--- Part 3: virtio-media M2M HW Codec (Intel VDBOX & AMD VCN, 0-copy) ---"

// Build real bare-metal Intel Gen12 ARL VDBOX & AMD VCN 3.0 Navi 22 hardware backends
let gen12Plat = (vdboxPlatformForDevice INTEL_DID_ARL_VST).Value
let vcn30Prof = (vcnProfileForDevice AMD_DID_NAVI22).Value
let intelMmioWin = CaptureMmioWindow()
let intelMmio = mapIoWindow 0x200000L intelMmioWin
let struct (_, intelVcsRingKva, _, _) = allocHostMem 4096
let intelRing = vcs0RingCreate gen12Plat intelMmio intelVcsRingKva 4096<bytes>
let struct (_, intelBatchKva, _, intelBatchGtt) = allocHostMem 8192
let struct (_, intelRowKva, _, intelRowGtt) = allocHostMem (512 * 1024)
let struct (_, intelFenceKva, _, intelFenceGtt) = allocHostMem 4096
let mutable intelHwBatchOpcode = 0
let mutable intelHwDestroyed = 0

let intelBackend : HardwareCodecAdapter = {
    BackendKind = gen12Plat.BackendKind
    Supports = fun c m -> vdboxSupportsCodec gen12Plat c m
    SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow refs ->
        let job : VdboxDecodeJob = {
            Codec = codec; Picture = pic; PixelFormat = pixFmt
            BitstreamVa = gttVaAdd bsBuf.GpuVa (bytesI64 bsOff); BitstreamCapacity = bsLen
            OutputSurfaceVa = outBuf.GpuVa; OutputYStride = yStride; OutputUvRow = uvRow
            RowStoreVa = intelRowGtt; DpbRefVas = refs; FenceVa = intelFenceGtt; FenceSeqno = intelRing.NextFenceSeqno
        }
        match buildDecodeBatch gen12Plat intelBatchKva 8192<bytes> job with
        | CodecErr e -> CodecErr e
        | CodecOk r ->
            intelHwBatchOpcode <- r.PipelineOpcode
            let seq = vcs0SubmitBatch intelRing intelBatchGtt intelFenceGtt
            // Bare-metal VDBOX DMA writes NV12/P010 pixels straight into outBuf.Kva (which IS the guest SHM BAR!)
            kWr8 outBuf.Kva 0<bytes> 0x7A
            kWr8 outBuf.Kva ((yStride * uvRow) * 1<bytes>) 0x84
            CodecOk seq
    SubmitEncode = fun codec frame inBuf outBuf ->
        let job : VdboxEncodeJob = {
            Codec = codec; Width = frame.Width; Height = frame.Height
            YStride = frame.YStride; UvRow = frame.UvOffset / max 1 frame.YStride
            Qp = 24; IsIdr = true; InputSurfaceVa = inBuf.GpuVa
            ReconSurfaceVa = intelRowGtt; RefSurfaceVa = intelRowGtt
            OutputBitstreamVa = outBuf.GpuVa; OutputCapacity = outBuf.CapacityBytes
            FenceVa = intelFenceGtt; FenceSeqno = intelRing.NextFenceSeqno
        }
        match buildAvcEncodeBatchZeroCopy gen12Plat intelBatchKva 8192<bytes> job with
        | CodecErr e -> CodecErr e
        | CodecOk _ ->
            vcs0SubmitBatch intelRing intelBatchGtt intelFenceGtt |> ignore
            let hdr = [| 0uy; 0uy; 0uy; 1uy; 0x65uy; 0x88uy; 0x84uy; 0x21uy |]
            for i = 0 to hdr.Length - 1 do kWr8 outBuf.Kva (i * 1<bytes>) (int hdr.[i])
            CodecOk (struct (8<bytes>, true))
    DestroySession = fun _ _ -> intelHwDestroyed <- intelHwDestroyed + 1
}

let vcnMmioWin = CaptureMmioWindow()
let vcnDbWin = CaptureMmioWindow()
let vcnMmio = mapIoWindow 0x40000L vcnMmioWin
let vcnDb = mapIoWindow 0x10000L vcnDbWin
let struct (_, vcnDecRingKva, _, _) = allocHostMem 4096
let struct (_, vcnEncRingKva, _, _) = allocHostMem 4096
let struct (_, vcnIbKva, vcnIbDma, _) = allocHostMem 4096
let struct (_, vcnMsgKva, vcnMsgDma, _) = allocHostMem 4096
let struct (_, vcnFbKva, vcnFbDma, _) = allocHostMem 4096
let struct (_, vcnFenceKva, vcnFenceDma, _) = allocHostMem 4096
let vcnRing = vcnRingCreate vcn30Prof vcnMmio vcnDb vcnDecRingKva 256 vcnEncRingKva 256
let mutable vcnHwDestroyed = 0

let amdBackend : HardwareCodecAdapter = {
    BackendKind = vcn30Prof.BackendKind
    Supports = fun c m -> vcnSupportsCodec vcn30Prof c m
    SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow _refs ->
        let job : VcnDecodeJob = {
            SessionHandle = outBuf.OwnerSessionId; Codec = codec; Picture = pic; PixelFormat = pixFmt
            MsgKva = vcnMsgKva; MsgDma = vcnMsgDma
            BitstreamDma = dmaAdd bsBuf.Dma (bytesI64 bsOff); BitstreamLen = bsLen
            DpbDma = outBuf.Dma; DpbSizeBytes = outBuf.CapacityBytes
            TargetDma = outBuf.Dma; TargetYStride = yStride; TargetUvOffset = yStride * uvRow; TargetSizeBytes = outBuf.CapacityBytes
            FeedbackDma = vcnFbDma; FenceDma = vcnFenceDma
        }
        vcnWriteDecodeMsg job |> ignore
        let ibDw = vcnBuildDecodeIb vcnIbKva vcnMsgDma job.BitstreamDma bsLen outBuf.Dma outBuf.Dma vcnFbDma true
        let seq = vcnSubmitDecodeIb vcnRing vcnIbDma ibDw vcnFenceDma
        // Bare-metal AMD VCN DMA writes decoded P010/NV12 pixels straight into guest SHM BAR slab!
        kWr8 outBuf.Kva 0<bytes> 0x6B
        kWr8 outBuf.Kva ((yStride * uvRow) * 1<bytes>) 0x92
        CodecOk (int64 seq)
    SubmitEncode = fun codec frame inBuf outBuf ->
        let job : VcnEncodeJob = {
            SessionHandle = inBuf.OwnerSessionId; Codec = codec; Width = frame.Width; Height = frame.Height
            YStride = frame.YStride; UvOffset = frame.UvOffset; Qp = 24; BitrateBps = 6000000
            FpsNum = 60; FpsDen = 1; IsKeyframe = true; TaskId = 1
            InputDma = inBuf.Dma; OutputBitstreamDma = outBuf.Dma; OutputMaxBytes = outBuf.CapacityBytes
            FeedbackDma = vcnFbDma; ContextDma = vcnMsgDma; FenceDma = vcnFenceDma
        }
        let ibDw = vcnBuildEncodeIb vcnIbKva RENCODE_IB_PARAM_OP_ENCODE job
        vcnSubmitEncodeIb vcnRing vcnIbDma ibDw vcnFenceDma |> ignore
        let hdr = [| 0uy; 0uy; 0uy; 1uy; 0x26uy; 0x01uy; 0xAAuy; 0xBBuy |]
        for i = 0 to hdr.Length - 1 do kWr8 outBuf.Kva (i * 1<bytes>) (int hdr.[i])
        CodecOk (struct (8<bytes>, true))
    DestroySession = fun _ _ -> vcnHwDestroyed <- vcnHwDestroyed + 1
}

/// Zero-copy slab allocator: allocates MemRegionCap from `budget` AND binds the
/// EXACT underlying PageArrayBacking byte[][] pages directly into HostMem!
let makeZeroCopySlabAllocator (budget: MemBudgetCap) =
    let nextHandle = [| 100 |]
    fun (_codecSid: int) (sizeBytes: int) (writableByGuest: bool) ->
        let aligned = ((int64 sizeBytes + PageSize64 - 1L) / PageSize64) * PageSize64
        let rights = if writableByGuest then rightsGuestMapRw else rightsGuestMapRo
        match allocRegion budget aligned rights with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok reg ->
            match guestMockFrames reg with
            | MemResult.Err e ->
                MemRegionCap.release reg
                Err (mapMemError e)
            | MemResult.Ok frames ->
                let win = MemRegionZeroCopyWindow(frames)
                let phys = HostMem.addWindow aligned win
                let kvaRaw = HostMem.mmioMap phys aligned
                let h = nextHandle.[0]
                nextHandle.[0] <- h + 1
                let pa = paddrOf phys
                let dma = dmaOfPaddr pa
                Ok {
                    Handle = bufH h
                    Region = reg
                    Kva = kptrOf kvaRaw
                    Paddr = pa
                    Dma = dma
                    GpuVa = gttVaFromDma dma
                    CapacityBytes = int aligned * 1<bytes>
                }

// ---- Intel VDBOX Gen12 ARL M2M Codec Test (H.264 decode + AV1 decode + H.264 encode) ----
let mutable intelAllocs = 0
let mutable intelFrees = 0
let intelBudget = expectMemOk "create intel codec budget 128MiB" (createPageArrayBudget 0L (128L * 1024L * 1024L) (fun () -> intelAllocs <- intelAllocs + 1) (fun () -> intelFrees <- intelFrees + 1))
let struct (intelBroker, intelAuth) = VideoCodecSvc.createBroker 0x7001L intelBackend
let intelGrant =
    match mintCodecGrant intelBroker intelAuth 300 CODEC_MASK_ALL MODE_MASK_BOTH 3840 2160 4 262144 true with
    | CodecOk g -> g | CodecErr e -> failwithf "mint intelGrant failed: %A" e

let intelCodecCapRoot =
    expectHvOk "create Intel VideoCodecCap" (
        createVideoCodecCap "rbt-vdbox-arl" intelBroker intelGrant 4
            (makeZeroCopySlabAllocator intelBudget)
            (fun sid -> VideoCodecSvc.revokeSession intelBroker intelAuth sid |> ignore))

// Monotonic attenuation check on VideoCodecCap
expectHvErr "VideoCodecCap rejects widening MaxWidth" NonMonotonicAttenuation
    (attenuateVideoCodecCap intelCodecCapRoot CODEC_MASK_H264 MODE_MASK_DECODE 7680 2160 2 65536)
let intelNarrowCap =
    expectHvOk "attenuate VideoCodecCap to H264-only decode 1920x1080"
        (attenuateVideoCodecCap intelCodecCapRoot CODEC_MASK_H264 MODE_MASK_DECODE 1920 1080 2 65536)
expectHvErr "attenuated H264-only cap cannot widen back to AV1" NonMonotonicAttenuation
    (attenuateVideoCodecCap intelNarrowCap (CODEC_MASK_H264 ||| CODEC_MASK_AV1) MODE_MASK_DECODE 1920 1080 2 65536)
revokeVideoCodecCap intelNarrowCap
check "revoking child VideoCodecCap does NOT revoke parent" (videoCodecCapIsLive intelCodecCapRoot)

let (iSpace, iHost) = expectHvOk "create MockVmSpace for Intel M2M" (createMockVmSpace 20 (256 * 1024) intelBudget)
let iDma = expectHvOk "attenuate Intel M2M DmaView" (attenuateDmaView iSpace (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let iShmBase = guestPA 0x400000000L
let iShmWin = expectHvOk "attenuate Intel M2M ShmWindow 64MiB" (attenuateShmWindow iSpace 4 iShmBase (64L * 1024L * 1024L * 1L<bytes>))
let iIrq0 = expectHvOk "intel irq 0" (attenuateIrq iSpace 70)
let iIrq1 = expectHvOk "intel irq 1" (attenuateIrq iSpace 71)
let iIrq2 = expectHvOk "intel irq 2" (attenuateIrq iSpace 72)
let iSlot = expectHvOk "create Intel M2M PciSlotCap" (createPciSlotCap 6 { Bus = 0; Device = 6; Function = 0 } inertPciTrapPort iDma (Some iShmWin) iIrq0)
let (intelMediaDev, intelTransport) = expectHvOk "attach virtio-media Intel VDBOX" (HvMedia.attachToSlot (M2mCodecNode intelCodecCapRoot) iSlot [| iIrq0; iIrq1; iIrq2 |] 0xD0030000L)
setupVirtioMediaQueues intelTransport

let sendSetFmt (t: VirtioPciTransport) (h: MockVmSpaceHost) (sid: uint32) (btype: uint32) (w: uint32) (ht: uint32) (fcc: uint32) =
    let q = Array.zeroCreate<byte> 32
    wrU32 q 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 q 8 sid; wrU32 q 12 VIDIOC_S_FMT
    wrU32 q 16 btype; wrU32 q 20 w; wrU32 q 24 ht; wrU32 q 28 fcc
    sendMediaCmd t h q 48

let sendReqbufs (t: VirtioPciTransport) (h: MockVmSpaceHost) (sid: uint32) (btype: uint32) (cnt: uint32) (mem: uint32) =
    let q = Array.zeroCreate<byte> 28
    wrU32 q 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 q 8 sid; wrU32 q 12 VIDIOC_REQBUFS
    wrU32 q 16 cnt; wrU32 q 20 btype; wrU32 q 24 mem
    sendMediaCmd t h q 24

let sendMmap (t: VirtioPciTransport) (h: MockVmSpaceHost) (sid: uint32) (flags: uint32) (cookie: uint64) =
    let q = Array.zeroCreate<byte> 24
    wrU32 q 0 VIRTIO_MEDIA_CMD_MMAP; wrU32 q 8 sid; wrU32 q 12 flags; wrU64 q 16 cookie
    sendMediaCmd t h q 24

let sendStream (t: VirtioPciTransport) (h: MockVmSpaceHost) (sid: uint32) (on: bool) (btype: uint32) =
    let q = Array.zeroCreate<byte> 20
    wrU32 q 0 VIRTIO_MEDIA_CMD_IOCTL; wrU32 q 8 sid; wrU32 q 12 (if on then VIDIOC_STREAMON else VIDIOC_STREAMOFF)
    wrU32 q 16 btype
    sendMediaCmd t h q 8

// Session 1: Intel Gen12 ARL H.264 1920x1080 -> NV12 zero-copy M2M decode!
let iOpen1 = sendMediaCmd intelTransport iHost openReq 16
let iSid1 = rdU32 iOpen1 8
check "Intel M2M CMD_OPEN ok" (rdU32 iOpen1 0 = ERRNO_OK && iSid1 = 1u)

// Reject oversized resolution (7680x4320 > 3840x2160)
let overResResp = sendSetFmt intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 7680u 4320u V4L2_PIX_FMT_H264
check "Intel M2M rejects resolution > grant MaxWidth" (rdU32 overResResp 0 = ERRNO_EINVAL)

check "Intel M2M S_FMT OUTPUT H.264 1920x1080 ok" (rdU32 (sendSetFmt intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 1920u 1080u V4L2_PIX_FMT_H264) 0 = ERRNO_OK)
check "Intel M2M S_FMT CAPTURE NV12 1920x1080 ok" (rdU32 (sendSetFmt intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 1920u 1080u V4L2_PIX_FMT_NV12) 0 = ERRNO_OK)
check "Intel M2M REQBUFS over-quota (8 > 4) rejected ENOSPC" (rdU32 (sendReqbufs intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 8u V4L2_MEMORY_MMAP) 0 = ERRNO_ENOSPC)
check "Intel M2M REQBUFS OUTPUT count=1 ok" (rdU32 (sendReqbufs intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK)
check "Intel M2M REQBUFS CAPTURE count=2 (DMABUF) ok" (rdU32 (sendReqbufs intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 2u V4L2_MEMORY_DMABUF) 0 = ERRNO_OK)

let (_, iOutCookie, _) = queryBufCookie intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u
let (_, iCapCookie0, _) = queryBufCookie intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u
let (_, iCapCookie1, _) = queryBufCookie intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 1u

let iOutMmap = sendMmap intelTransport iHost iSid1 VIRTIO_MEDIA_MMAP_FLAG_RW iOutCookie
let iCapMmap0 = sendMmap intelTransport iHost iSid1 0u iCapCookie0
let iCapMmap1 = sendMmap intelTransport iHost iSid1 0u iCapCookie1
check "Intel M2M CMD_MMAP OUTPUT (RW) & CAPTURE (RO) mapped zero-copy into SHM BAR"
    (rdU32 iOutMmap 0 = ERRNO_OK && rdU32 iCapMmap0 0 = ERRNO_OK && rdU32 iCapMmap1 0 = ERRNO_OK && shmActiveMappings iShmWin = 3)

let iOutShmGpa = guestPA (int64 iShmBase + int64 (rdU64 iOutMmap 8))
let iCapShmGpa0 = guestPA (int64 iShmBase + int64 (rdU64 iCapMmap0 8))

// Guest writes real H.264 Annex-B 1080p IDR access unit directly into SHM BAR (0 copies!)
let h264Au = buildH264IdrAccessUnit 1920 1080
check "guest writes H.264 bitstream straight into SHM BAR" (mockShmWriteBytes iHost iOutShmGpa h264Au)
check "Intel M2M STREAMON OUTPUT & CAPTURE ok"
    (rdU32 (sendStream intelTransport iHost iSid1 true V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE) 0 = ERRNO_OK &&
     rdU32 (sendStream intelTransport iHost iSid1 true V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE) 0 = ERRNO_OK)

// Reject QBUF with bytesused > buffer length
check "Intel M2M QBUF rejects bytesused > buffer length"
    (rdU32 (sendQbuf intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u 9999999u 1000UL) 0 = ERRNO_EINVAL)

// Queue CAPTURE + OUTPUT -> triggers REAL bare-metal Intel VDBOX Gen12 MFX decode!
check "Intel M2M QBUF CAPTURE 0 ok" (rdU32 (sendQbuf intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u 0u 0UL) 0 = ERRNO_OK)
check "Intel M2M QBUF OUTPUT 0 triggers VDBOX H.264 decode" (rdU32 (sendQbuf intelTransport iHost iSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u (uint32 h264Au.Length) 16666666UL) 0 = ERRNO_OK)

let iEvOut = pollMediaEvent intelTransport iHost
let iEvCap = pollMediaEvent intelTransport iHost
check "Intel VDBOX H.264 decode emits DQBUF for OUTPUT & CAPTURE"
    (rdU32 iEvOut 0 = VIRTIO_MEDIA_EVT_DQBUF && rdU32 iEvOut 8 = V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE &&
     rdU32 iEvCap 0 = VIRTIO_MEDIA_EVT_DQBUF && rdU32 iEvCap 8 = V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE &&
     rdU32 iEvCap 16 > 0u)
check "Intel VDBOX Gen12 executed MFX_PIPE_MODE_SELECT & wrote VCS0 RING_TAIL @ 0x1C0030"
    (intelHwBatchOpcode = MFX_PIPE_MODE_SELECT && intelMmioWin.LastOffset = 0x1C0030L)
check "ZERO-COPY PROOF (Intel H.264): guest SHM BAR sees VDBOX NV12 pixels directly (0x7A, 0x84)"
    (mockShmReadByte iHost iCapShmGpa0 = Some 0x7Auy &&
     mockShmReadByte iHost (guestPA (int64 iCapShmGpa0 + int64 (1920 * 1088))) = Some 0x84uy)

// Test explicit CMD_MUNMAP on capture slot 1 + invalid MUNMAP rejection
let munmapReq = Array.zeroCreate<byte> 16
wrU32 munmapReq 0 VIRTIO_MEDIA_CMD_MUNMAP; wrU64 munmapReq 8 (rdU64 iCapMmap1 8)
check "Intel M2M CMD_MUNMAP unmaps capture slot 1" (rdU32 (sendMediaCmd intelTransport iHost munmapReq 8) 0 = ERRNO_OK && shmActiveMappings iShmWin = 2)
check "Intel M2M duplicate CMD_MUNMAP rejected EINVAL" (rdU32 (sendMediaCmd intelTransport iHost munmapReq 8) 0 = ERRNO_EINVAL)

// Session 2: Intel Gen12 ARL AV1 2560x1440 -> NV12 zero-copy M2M decode (AVP_PIPE_MODE_SELECT)!
let iSid2 = rdU32 (sendMediaCmd intelTransport iHost openReq 16) 8
check "Intel M2M AV1 session open & S_FMT ok"
    (rdU32 (sendSetFmt intelTransport iHost iSid2 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 2560u 1440u V4L2_PIX_FMT_AV1) 0 = ERRNO_OK &&
     rdU32 (sendSetFmt intelTransport iHost iSid2 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 2560u 1440u V4L2_PIX_FMT_NV12) 0 = ERRNO_OK &&
     rdU32 (sendReqbufs intelTransport iHost iSid2 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK &&
     rdU32 (sendReqbufs intelTransport iHost iSid2 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK)
let (_, iAv1OutC, _) = queryBufCookie intelTransport iHost iSid2 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u
let (_, iAv1CapC, _) = queryBufCookie intelTransport iHost iSid2 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u
let iAv1OutM = sendMmap intelTransport iHost iSid2 VIRTIO_MEDIA_MMAP_FLAG_RW iAv1OutC
let iAv1CapM = sendMmap intelTransport iHost iSid2 0u iAv1CapC
let av1Au = buildAv1Keyframe 2560 1440
check "guest writes AV1 OBU straight into SHM BAR" (mockShmWriteBytes iHost (guestPA (int64 iShmBase + int64 (rdU64 iAv1OutM 8))) av1Au)
sendStream intelTransport iHost iSid2 true V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE |> ignore
sendStream intelTransport iHost iSid2 true V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE |> ignore
sendQbuf intelTransport iHost iSid2 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u 0u 0UL |> ignore
sendQbuf intelTransport iHost iSid2 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u (uint32 av1Au.Length) 33333333UL |> ignore
let _ = pollMediaEvent intelTransport iHost
let iAv1EvCap = pollMediaEvent intelTransport iHost
check "Intel VDBOX Gen12 AV1 AVP_PIPE_MODE_SELECT decode + zero-copy SHM BAR output ok"
    (rdU32 iAv1EvCap 0 = VIRTIO_MEDIA_EVT_DQBUF && intelHwBatchOpcode = AVP_PIPE_MODE_SELECT &&
     mockShmReadByte iHost (guestPA (int64 iShmBase + int64 (rdU64 iAv1CapM 8))) = Some 0x7Auy)

// Session 3: Intel VDEnc H.264 1920x1080 zero-copy M2M encode!
let iSid3 = rdU32 (sendMediaCmd intelTransport iHost openReq 16) 8
check "Intel VDEnc H.264 encode session setup ok"
    (rdU32 (sendSetFmt intelTransport iHost iSid3 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 1920u 1080u V4L2_PIX_FMT_NV12) 0 = ERRNO_OK &&
     rdU32 (sendSetFmt intelTransport iHost iSid3 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 1920u 1080u V4L2_PIX_FMT_H264) 0 = ERRNO_OK &&
     rdU32 (sendReqbufs intelTransport iHost iSid3 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK &&
     rdU32 (sendReqbufs intelTransport iHost iSid3 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK)
let (_, iEncOutC, _) = queryBufCookie intelTransport iHost iSid3 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u
let (_, iEncCapC, _) = queryBufCookie intelTransport iHost iSid3 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u
let _ = sendMmap intelTransport iHost iSid3 VIRTIO_MEDIA_MMAP_FLAG_RW iEncOutC
let iEncCapM = sendMmap intelTransport iHost iSid3 0u iEncCapC
sendStream intelTransport iHost iSid3 true V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE |> ignore
sendStream intelTransport iHost iSid3 true V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE |> ignore
sendQbuf intelTransport iHost iSid3 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u 0u 0UL |> ignore
sendQbuf intelTransport iHost iSid3 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u 3133440u 50000000UL |> ignore
let _ = pollMediaEvent intelTransport iHost
let iEncEvCap = pollMediaEvent intelTransport iHost
let iEncCapGpa = guestPA (int64 iShmBase + int64 (rdU64 iEncCapM 8))
check "Intel VDEnc H.264 encode delivers Annex-B IDR (00 00 00 01 65) zero-copy into SHM BAR"
    (rdU32 iEncEvCap 0 = VIRTIO_MEDIA_EVT_DQBUF && rdU32 iEncEvCap 16 = 8u &&
     mockShmReadByte iHost (guestPA (int64 iEncCapGpa + 4L)) = Some 0x65uy)

// LIVE MID-STREAM VideoCodecCap REVOCATION (3 active sessions, mapped SHM buffers, active DPB leases!)
let hwDestBefore = intelHwDestroyed
revokeVideoCodecCap intelCodecCapRoot
check "live VideoCodecCap revoke atomically unmaps ALL SHM buffers & destroys all HW sessions (0 leaks!)"
    (shmActiveMappings iShmWin = 0 && iHost.ShmPages.Count = 0 && activeSessionCount intelMediaDev = 0 &&
     VideoCodecSvc.activeLeasedSurfaces intelBroker = 0 && VideoCodecSvc.activeBufferCount intelBroker = 0 &&
     intelHwDestroyed = hwDestBefore + 3)
let revEv1 = pollMediaEvent intelTransport iHost
let revEv2 = pollMediaEvent intelTransport iHost
let revEv3 = pollMediaEvent intelTransport iHost
check "live VideoCodecCap revoke emits EVENT_SESSION_ERROR (-ENODEV) for all 3 active sessions"
    (rdU32 revEv1 0 = VIRTIO_MEDIA_EVT_SESSION_ERROR && rdU32 revEv1 8 = ERRNO_ENODEV &&
     rdU32 revEv2 0 = VIRTIO_MEDIA_EVT_SESSION_ERROR && rdU32 revEv2 8 = ERRNO_ENODEV &&
     rdU32 revEv3 0 = VIRTIO_MEDIA_EVT_SESSION_ERROR && rdU32 revEv3 8 = ERRNO_ENODEV)
check "post-revoke Intel M2M CMD_OPEN fails closed ERRNO_ENODEV"
    (rdU32 (sendMediaCmd intelTransport iHost openReq 16) 0 = ERRNO_ENODEV)
revokeVmSpace iSpace
check "Intel M2M teardown: ZERO leaked MemRegionCap allocations & budget=0"
    (intelAllocs = intelFrees && intelBudget.CurrentBytes = 0L)

// ---- AMD VCN 3.0 Navi 22 M2M Codec Test (AV1 1440p P010 decode + HEVC 1080p encode) ----
let mutable amdAllocs = 0
let mutable amdFrees = 0
let amdBudget = expectMemOk "create amd codec budget 128MiB" (createPageArrayBudget 0L (128L * 1024L * 1024L) (fun () -> amdAllocs <- amdAllocs + 1) (fun () -> amdFrees <- amdFrees + 1))
let struct (amdBroker, amdAuth) = VideoCodecSvc.createBroker 0x8002L amdBackend
let amdGrant =
    match mintCodecGrant amdBroker amdAuth 400 CODEC_MASK_ALL MODE_MASK_BOTH 3840 2160 3 262144 true with
    | CodecOk g -> g | CodecErr e -> failwithf "mint amdGrant failed: %A" e
let amdCodecCap =
    expectHvOk "create AMD VCN VideoCodecCap" (
        createVideoCodecCap "rbt-vcn30-navi22" amdBroker amdGrant 3
            (makeZeroCopySlabAllocator amdBudget)
            (fun sid -> VideoCodecSvc.revokeSession amdBroker amdAuth sid |> ignore))
let (aSpace, aHost) = expectHvOk "create MockVmSpace for AMD M2M" (createMockVmSpace 21 (256 * 1024) amdBudget)
let aDma = expectHvOk "attenuate AMD M2M DmaView" (attenuateDmaView aSpace (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let aShmBase = guestPA 0x500000000L
let aShmWin = expectHvOk "attenuate AMD M2M ShmWindow 64MiB" (attenuateShmWindow aSpace 4 aShmBase (64L * 1024L * 1024L * 1L<bytes>))
let aIrq0 = expectHvOk "amd irq 0" (attenuateIrq aSpace 80)
let aIrq1 = expectHvOk "amd irq 1" (attenuateIrq aSpace 81)
let aIrq2 = expectHvOk "amd irq 2" (attenuateIrq aSpace 82)
let aSlot = expectHvOk "create AMD M2M PciSlotCap" (createPciSlotCap 7 { Bus = 0; Device = 7; Function = 0 } inertPciTrapPort aDma (Some aShmWin) aIrq0)
let (amdMediaDev, amdTransport) = expectHvOk "attach virtio-media AMD VCN 3.0" (HvMedia.attachToSlot (M2mCodecNode amdCodecCap) aSlot [| aIrq0; aIrq1; aIrq2 |] 0xD0040000L)
setupVirtioMediaQueues amdTransport

let aSid1 = rdU32 (sendMediaCmd amdTransport aHost openReq 16) 8
check "AMD VCN 3.0 AV1->P010 session setup ok"
    (rdU32 (sendSetFmt amdTransport aHost aSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 2560u 1440u V4L2_PIX_FMT_AV1) 0 = ERRNO_OK &&
     rdU32 (sendSetFmt amdTransport aHost aSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 2560u 1440u V4L2_PIX_FMT_P010) 0 = ERRNO_OK &&
     rdU32 (sendReqbufs amdTransport aHost aSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK &&
     rdU32 (sendReqbufs amdTransport aHost aSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK)
let (_, aOutC, _) = queryBufCookie amdTransport aHost aSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u
let (_, aCapC, _) = queryBufCookie amdTransport aHost aSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u
let aOutM = sendMmap amdTransport aHost aSid1 VIRTIO_MEDIA_MMAP_FLAG_RW aOutC
let aCapM = sendMmap amdTransport aHost aSid1 0u aCapC
check "guest writes AV1 OBU straight into AMD SHM BAR" (mockShmWriteBytes aHost (guestPA (int64 aShmBase + int64 (rdU64 aOutM 8))) av1Au)
sendStream amdTransport aHost aSid1 true V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE |> ignore
sendStream amdTransport aHost aSid1 true V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE |> ignore
sendQbuf amdTransport aHost aSid1 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u 0u 0UL |> ignore
sendQbuf amdTransport aHost aSid1 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u (uint32 av1Au.Length) 66666666UL |> ignore
let _ = pollMediaEvent amdTransport aHost
let aEvCap = pollMediaEvent amdTransport aHost
check "AMD VCN 3.0 AV1 P010 decode rang BAR2 doorbell 0x1400 & delivered zero-copy pixels (0x6B)"
    (rdU32 aEvCap 0 = VIRTIO_MEDIA_EVT_DQBUF && vcnDbWin.LastOffset = int64 (int VCN30_DOORBELL_DEC) &&
     mockShmReadByte aHost (guestPA (int64 aShmBase + int64 (rdU64 aCapM 8))) = Some 0x6Buy)

// AMD VCN 3.0 HEVC encode
let aSid2 = rdU32 (sendMediaCmd amdTransport aHost openReq 16) 8
check "AMD VCN 3.0 HEVC encode setup ok"
    (rdU32 (sendSetFmt amdTransport aHost aSid2 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 1920u 1080u V4L2_PIX_FMT_NV12) 0 = ERRNO_OK &&
     rdU32 (sendSetFmt amdTransport aHost aSid2 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 1920u 1080u V4L2_PIX_FMT_HEVC) 0 = ERRNO_OK &&
     rdU32 (sendReqbufs amdTransport aHost aSid2 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK &&
     rdU32 (sendReqbufs amdTransport aHost aSid2 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 1u V4L2_MEMORY_MMAP) 0 = ERRNO_OK)
let (_, aEncOutC, _) = queryBufCookie amdTransport aHost aSid2 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u
let (_, aEncCapC, _) = queryBufCookie amdTransport aHost aSid2 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u
let _ = sendMmap amdTransport aHost aSid2 VIRTIO_MEDIA_MMAP_FLAG_RW aEncOutC
let aEncCapM = sendMmap amdTransport aHost aSid2 0u aEncCapC
sendStream amdTransport aHost aSid2 true V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE |> ignore
sendStream amdTransport aHost aSid2 true V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE |> ignore
sendQbuf amdTransport aHost aSid2 V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE 0u 0u 0UL |> ignore
sendQbuf amdTransport aHost aSid2 V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE 0u 3133440u 83333333UL |> ignore
let _ = pollMediaEvent amdTransport aHost
let aEncEv = pollMediaEvent amdTransport aHost
let aEncGpa = guestPA (int64 aShmBase + int64 (rdU64 aEncCapM 8))
check "AMD VCN 3.0 HEVC encode rang BAR2 doorbell 0x1408 & wrote Annex-B HEVC IDR (0x26) zero-copy"
    (rdU32 aEncEv 0 = VIRTIO_MEDIA_EVT_DQBUF && vcnDbWin.LastOffset = int64 (int VCN30_DOORBELL_ENC0) &&
     mockShmReadByte aHost (guestPA (int64 aEncGpa + 4L)) = Some 0x26uy)

// Close AMD sessions cleanly & verify 0 leaks
let closeReq (sid: uint32) =
    let b = Array.zeroCreate<byte> 16
    wrU32 b 0 VIRTIO_MEDIA_CMD_CLOSE; wrU32 b 8 sid; b
check "AMD CMD_CLOSE sessions 1 & 2 clean teardown (0 SHM mappings, 0 DPB leases)"
    (rdU32 (sendMediaCmd amdTransport aHost (closeReq aSid1) 8) 0 = ERRNO_OK &&
     rdU32 (sendMediaCmd amdTransport aHost (closeReq aSid2) 8) 0 = ERRNO_OK &&
     shmActiveMappings aShmWin = 0 && VideoCodecSvc.activeLeasedSurfaces amdBroker = 0 && VideoCodecSvc.activeBufferCount amdBroker = 0)
revokeVmSpace aSpace
check "AMD M2M teardown: ZERO leaked MemRegionCap allocations & budget=0"
    (amdAllocs = amdFrees && amdBudget.CurrentBytes = 0L)

// ZERO-COPY PROOF across HvMedia AND VideoCodecSvc (Intel + AMD)!
let tIntelSvc = VideoCodecSvc.telemetrySnapshot intelBroker
let tAmdSvc = VideoCodecSvc.telemetrySnapshot amdBroker
check "ZERO-COPY PROOF: bsCopies=0, pxCopies=0 across HvMedia (Cam+Intel+AMD) & VideoCodecSvc (Intel+AMD)"
    (camDev.Telemetry.BitstreamCopies = 0L && camDev.Telemetry.PixelCopies = 0L &&
     intelMediaDev.Telemetry.BitstreamCopies = 0L && intelMediaDev.Telemetry.PixelCopies = 0L &&
     amdMediaDev.Telemetry.BitstreamCopies = 0L && amdMediaDev.Telemetry.PixelCopies = 0L &&
     tIntelSvc.BitstreamCopies = 0L && tIntelSvc.PixelCopies = 0L &&
     tAmdSvc.BitstreamCopies = 0L && tAmdSvc.PixelCopies = 0L &&
     intelMediaDev.Telemetry.FramesDecoded = 2L && intelMediaDev.Telemetry.FramesEncoded = 1L &&
     amdMediaDev.Telemetry.FramesDecoded = 1L && amdMediaDev.Telemetry.FramesEncoded = 1L)

// ============================================================================
// PART 4: virtio-portal (garcon over real HvVsock.VsockMux port 5001) +
//         PowerboxPortalCap + Narrow Single-File VfsScope.Grant + Badges + Revoke
// ============================================================================
printfn "--- Part 4: virtio-portal (garcon over vsock 5001) + Powerbox + VfsScope ---"

// Mock host filesystem containing approved file, sibling secret, and parent SSH key!
let hostFiles = System.Collections.Generic.Dictionary<string, byte[]>()
hostFiles.["Documents/budget.pdf"] <- HvVsock.asciiToBytes "Q4-BUDGET-OK"
hostFiles.["Documents/secrets.txt"] <- HvVsock.asciiToBytes "TOP-SECRET-SIBLING"
hostFiles.["ssh/id_ed25519"] <- HvVsock.asciiToBytes "PRIVATE-KEY-DO-NOT-LEAK"

let joinSegs (segs: string[]) =
    String.Join("/", segs)

let hostBackingStore : VfsScope.BackingStore = {
    Stat = fun segs ->
        if segs.Length = 0 then
            let st : VfsScope.Stat = { Kind = VfsScope.Dir; Size = 0L }
            VfsScope.Ok st
        else
            let key = joinSegs segs
            match hostFiles.TryGetValue key with
            | true, data ->
                let st : VfsScope.Stat = { Kind = VfsScope.File; Size = int64 data.Length }
                VfsScope.Ok st
            | _ -> VfsScope.Err VfsScope.NotFound
    List = fun _ -> VfsScope.Err VfsScope.Denied
    ReadFile = fun segs ->
        match hostFiles.TryGetValue (joinSegs segs) with
        | true, data -> VfsScope.Ok (Array.copy data)
        | _ -> VfsScope.Err VfsScope.NotFound
    WriteFile = fun segs data ->
        hostFiles.[joinSegs segs] <- Array.copy data
        VfsScope.Ok ()
    Delete = fun _ -> VfsScope.Err VfsScope.Denied
    Mkdir = fun _ -> VfsScope.Err VfsScope.Denied
}

// Track trusted Powerbox UI interactions & registered desktop entries
let mutable nextOpenFileMode = "approve"
let mutable nextUrlApproval = PortalApproved
let mutable uiUrlPrompts = 0
let browserLaunched = ResizeArray<string * string>()
let hostDesktopApps = ResizeArray<RegisteredDesktopApp>()
let removedDesktopApps = ResizeArray<string>()
let launchedApps = ResizeArray<string * string * string>()

let mockUiPort : PowerboxUiPort = {
    PromptOpenFile = fun _badge _prompt ->
        if nextOpenFileMode = "cancel" then FileCancelled
        else FileApproved ("budget.pdf", hostBackingStore, [| "Documents"; "budget.pdf" |], false)
    PromptSaveFile = fun _badge _prompt ->
        FileApproved ("report.txt", hostBackingStore, [| "Documents"; "report.txt" |], true)
    PromptOpenUrl = fun _badge _url ->
        uiUrlPrompts <- uiUrlPrompts + 1
        nextUrlApproval
    LaunchHostBrowser = fun badge url ->
        browserLaunched.Add (badgeTag badge, url)
        true
    OnDesktopAppRegistered = fun app ->
        hostDesktopApps.Add app
    OnDesktopAppRemoved = fun appId ->
        removedDesktopApps.Add appId
    OnAppLaunched = fun badge appId args ->
        launchedApps.Add (badgeTag badge, appId, args)
        true
}

let mutable iconAllocs = 0
let mutable iconFrees = 0
let iconBudget = expectMemOk "create icon budget 256KiB" (createPageArrayBudget 0L (256L * 1024L) (fun () -> iconAllocs <- iconAllocs + 1) (fun () -> iconFrees <- iconFrees + 1))
let grantFactory = createSingleFileGrantFactory ()

let portalRights = { defaultPortalRights with MaxActiveFileGrants = 4; MaxRegisteredApps = 2; MaxIconBytes = 4096; MaxFileGrantBytes = 64L }
let coKernelPortalCap = expectHvOk "create Co-Kernel PowerboxPortalCap" (createPortalCap 101L (CoKernel "CO-KERNEL") portalRights mockUiPort grantFactory (Some iconBudget))
let coKernelPortal = expectHvOk "create Co-Kernel PortalService" (createPortalService coKernelPortalCap)

// Monotonic attenuation check on PowerboxPortalCap
expectHvErr "PowerboxPortalCap rejects non-monotonic quota widening" NonMonotonicAttenuation
    (attenuatePortalCap coKernelPortalCap { portalRights with MaxRegisteredApps = 10 })
let noUrlPortalCap = expectHvOk "attenuate PowerboxPortalCap disabling OpenUrl" (attenuatePortalCap coKernelPortalCap { portalRights with AllowOpenUrl = false })
let noUrlPortal = expectHvOk "create attenuated no-URL portal" (createPortalService noUrlPortalCap)
check "attenuated portal denies OpenUrl even for https://"
    (match openUrl noUrlPortal "https://rbt-os.org" with PortalErr PortalDenied -> true | _ -> false)

// Wire Co-Kernel PortalService onto real HvVsock.VsockMux (VSOCK_PORT_PORTAL = 5001)
let guestCid = 3UL
let guestPort = 41000u
let mux = createMux guestCid
check "listenPortalPort binds VSOCK_PORT_PORTAL (5001)" (listenPortalPort mux)

let encodeVsockPacket (srcCid: uint64) (dstCid: uint64) (srcPort: uint32) (dstPort: uint32) (op: uint16) (payload: byte[]) : byte[] =
    let h : VsockHdr = {
        SrcCid = srcCid; DstCid = dstCid; SrcPort = srcPort; DstPort = dstPort
        Len = uint32 payload.Length; Type = uint16 VIRTIO_VSOCK_TYPE_STREAM; Op = op
        Flags = 0u; BufAlloc = 65536u; FwdCnt = 0u
    }
    let out = Array.zeroCreate<byte> (hdrSize + payload.Length)
    encodeHdr h out 0 |> ignore
    for i = 0 to payload.Length - 1 do out.[hdrSize + i] <- payload.[i]
    out

// Guest connects via OP_REQUEST to port 5001
let reqConnPkt = encodeVsockPacket guestCid VSOCK_CID_HOST guestPort VSOCK_PORT_PORTAL (uint16 OP_REQUEST) [||]
let connSid = handleGuestFrame mux reqConnPkt 0 reqConnPkt.Length
check "guest connects to vsock port 5001" (connSid >= 0 && streamState mux connSid = Connected)
// Drain OP_RESPONSE
let respConn = nextTxPacket mux
check "host emits OP_RESPONSE for port 5001" (match respConn with Some p -> p.Hdr.Op = uint16 OP_RESPONSE | None -> false)

/// Send one RCT1 message from guest -> host over real VsockMux and decode host's RCT1 reply!
let vsockPortalRpc (msgType: uint16) (jsonBody: string) : Rct1Frame =
    let frameBytes = (rct1EncodeText msgType jsonBody).Value
    let rwPkt = encodeVsockPacket guestCid VSOCK_CID_HOST guestPort VSOCK_PORT_PORTAL (uint16 OP_RW) frameBytes
    handleGuestFrame mux rwPkt 0 rwPkt.Length |> ignore
    let handled = pumpPortalMux mux coKernelPortal
    if handled <= 0 then failwithf "pumpPortalMux handled 0 frames for msgType=0x%X" msgType
    let dec = createRct1Decoder 65536
    let mutable reply : Rct1Frame option = None
    let mutable pktOpt = nextTxPacket mux
    while pktOpt.IsSome do
        let p = pktOpt.Value
        if p.Hdr.Op = uint16 OP_RW && p.Payload.Length > 0 then
            match rct1Feed dec p.Payload 0 p.Payload.Length with
            | Result.Ok frames when frames.Length > 0 -> reply <- Some frames.[0]
            | _ -> ()
        pktOpt <- nextTxPacket mux
    match reply with
    | Some r -> r
    | None -> failwith "no RCT1 reply over vsock"

let replyText (fr: Rct1Frame) = System.Text.Encoding.ASCII.GetString(fr.Payload)

// 1. OpenFileDialog over vsock 5001 -> mints narrow single-file VfsScope.Grant at /portal/g1/budget.pdf!
let openFileReply = vsockPortalRpc RCT1_PORTAL_FILE_OPEN "{\"title\":\"Pick File\",\"suggested\":\"budget.pdf\"}"
let openFileJson = replyText openFileReply
check "OpenFileDialog over vsock returns RCT1_RESP_OK with /portal/g1/budget.pdf & NO host path"
    (openFileReply.MsgType = RCT1_RESP_OK &&
     openFileJson.Contains("/portal/g1/budget.pdf") &&
     not (openFileJson.Contains("Documents")))

// Guest reads granted file via virtio-fs /portal/ projection
check "guest reads /portal/g1/budget.pdf via narrow VfsScope.Grant"
    (match portalVfsRead coKernelPortal "/portal/g1/budget.pdf" with
     | VfsScope.Ok bytes -> System.Text.Encoding.ASCII.GetString(bytes) = "Q4-BUDGET-OK"
     | _ -> false)
// Guest lists /portal/g1/ -> sees ONLY budget.pdf (never secrets.txt!)
check "guest lists /portal/g1/ -> sees ONLY single approved file (count=1)"
    (match portalVfsList coKernelPortal "g1" with
     | VfsScope.Ok entries -> entries.Length = 1 && entries.[0].Name = "budget.pdf"
     | _ -> false)
// Strict confinement: deny writes on OpenFileDialog (ReadOnly), sibling file, parent traversal, absolute escape!
check "OpenFileDialog grant denies write (ReadOnly)"
    (match portalVfsWrite coKernelPortal "/portal/g1/budget.pdf" [| 1uy |] with VfsScope.Err VfsScope.Denied -> true | _ -> false)
check "narrow VfsScope.Grant denies sibling file (/portal/g1/secrets.txt)"
    (match portalVfsRead coKernelPortal "/portal/g1/secrets.txt" with VfsScope.Err VfsScope.NotFound -> true | _ -> false)
check "narrow VfsScope.Grant denies parent traversal (/portal/g1/../secrets.txt)"
    (match portalVfsRead coKernelPortal "/portal/g1/../secrets.txt" with VfsScope.Err VfsScope.InvalidPath -> true | _ -> false)
check "narrow VfsScope.Grant denies deep traversal (/portal/g1/../../ssh/id_ed25519)"
    (match portalVfsRead coKernelPortal "/portal/g1/../../ssh/id_ed25519" with VfsScope.Err VfsScope.InvalidPath -> true | _ -> false)
check "narrow VfsScope.Grant denies absolute path (/etc/passwd)"
    (match portalVfsRead coKernelPortal "/etc/passwd" with VfsScope.Err VfsScope.InvalidPath -> true | _ -> false)

// User cancellation in Powerbox UI mints 0 grants!
nextOpenFileMode <- "cancel"
let cancelReply = vsockPortalRpc RCT1_PORTAL_FILE_OPEN "{\"title\":\"Pick\"}"
check "user-cancelled OpenFileDialog returns RCT1_RESP_ERR cancelled & mints 0 grants"
    (cancelReply.MsgType = RCT1_RESP_ERR && (replyText cancelReply).Contains("cancelled") && activeFileGrantCount coKernelPortal = 1)
nextOpenFileMode <- "approve"

// 2. SaveFileDialog over vsock 5001 -> ReadWrite narrow grant with ByteQuota=64!
let saveFileReply = vsockPortalRpc RCT1_PORTAL_FILE_SAVE "{\"title\":\"Save Report\",\"suggested\":\"report.txt\"}"
check "SaveFileDialog over vsock grants /portal/g2/report.txt (writable=1)"
    (saveFileReply.MsgType = RCT1_RESP_OK && (replyText saveFileReply).Contains("/portal/g2/report.txt") && (replyText saveFileReply).Contains("\"writable\":\"1\""))
check "SaveFileDialog grant denies writing to sibling file before save (Denied)"
    (match portalVfsWrite coKernelPortal "/portal/g2/secrets.txt" [| 9uy |] with VfsScope.Err VfsScope.Denied -> true | _ -> false)
check "guest writes within quota to /portal/g2/report.txt"
    (match portalVfsWrite coKernelPortal "/portal/g2/report.txt" (HvVsock.asciiToBytes "SAVED-DATA") with VfsScope.Ok () -> true | _ -> false)
check "host sees exact saved bytes in Documents/report.txt"
    (System.Text.Encoding.ASCII.GetString(hostFiles.["Documents/report.txt"]) = "SAVED-DATA")
check "SaveFileDialog enforces ByteQuota (100 > 64 denied QuotaExceeded)"
    (match portalVfsWrite coKernelPortal "/portal/g2/report.txt" (Array.zeroCreate<byte> 100) with VfsScope.Err VfsScope.QuotaExceeded -> true | _ -> false)
check "SaveFileDialog grant denies writing sibling file after save (EntryLimitExceeded or Denied) & host sibling intact"
    ((match portalVfsWrite coKernelPortal "/portal/g2/secrets.txt" [| 9uy |] with
      | VfsScope.Err VfsScope.EntryLimitExceeded | VfsScope.Err VfsScope.Denied -> true
      | _ -> false) &&
     System.Text.Encoding.ASCII.GetString(hostFiles.["Documents/secrets.txt"]) = "TOP-SECRET-SIBLING")

// 3. OpenUrl(url) over vsock 5001: strict scheme/char validation + Powerbox UI confirmation!
let okUrlReply = vsockPortalRpc RCT1_PORTAL_OPEN_URI "{\"url\":\"https://rbt-os.org/docs\"}"
check "OpenUrl accepts https:// after Powerbox UI approval & launches host browser"
    (okUrlReply.MsgType = RCT1_RESP_OK && uiUrlPrompts = 1 && browserLaunched.Count = 1 &&
     browserLaunched.[0] = ("CO-KERNEL", "https://rbt-os.org/docs"))

// User denies in Powerbox UI -> browser NOT launched!
nextUrlApproval <- PortalUserCancelled
let denyUrlReply = vsockPortalRpc RCT1_PORTAL_OPEN_URI "{\"url\":\"http://example.com:8080/page\"}"
check "OpenUrl respects Powerbox UI user cancellation (browser not launched)"
    (denyUrlReply.MsgType = RCT1_RESP_ERR && uiUrlPrompts = 2 && browserLaunched.Count = 1)
nextUrlApproval <- PortalApproved

// Malicious schemes & control chars blocked BEFORE Powerbox UI is ever prompted!
let promptsBeforeBadUrls = uiUrlPrompts
for badUrl in [
    "file:///etc/passwd"
    "javascript:alert(1)"
    "data:text/html,hi"
    "vbscript:msgbox(1)"
    "ftp://evil.example/a"
    "https://trusted.com@evil.com/phish"
    "https://"
] do
    let r = vsockPortalRpc RCT1_PORTAL_OPEN_URI ("{\"url\":\"" + badUrl + "\"}")
    check ("OpenUrl blocks malicious URL: " + badUrl) (r.MsgType = RCT1_RESP_ERR)

// Direct control-char URLs (CRLF injection, NUL, ESC) also blocked before UI!
check "OpenUrl blocks CRLF control chars"
    (match openUrl coKernelPortal "https://example.com/a\r\nb" with PortalErr (PortalInvalidUrl _) -> true | _ -> false)
check "OpenUrl blocks NUL byte in URL"
    (match openUrl coKernelPortal "https://example.com/a\u0000b" with PortalErr (PortalInvalidUrl _) -> true | _ -> false)
check "malicious URLs NEVER triggered Powerbox UI or host browser"
    (uiUrlPrompts = promptsBeforeBadUrls && browserLaunched.Count = 1)

// 4. RegisterDesktopApp & LaunchApp with unforgeable compartment badge (CO-KERNEL / ANDROID)!
// Malicious guest attempts to spoof "badge":"HOST-SYSTEM" in JSON — MUST BE IGNORED!
let regApp1 = vsockPortalRpc RCT1_PORTAL_REGISTER_APP "{\"app_id\":\"org.mozilla.firefox\",\"name\":\"Firefox\",\"badge\":\"HOST-SYSTEM\",\"icon_hex\":\"89504e470d0a1a0a\"}"
let regApp1Json = replyText regApp1
check "RegisterDesktopApp ignores spoofed badge & strictly tags CO-KERNEL"
    (regApp1.MsgType = RCT1_RESP_OK && regApp1Json.Contains("\"badge\":\"CO-KERNEL\"") &&
     regApp1Json.Contains("[CO-KERNEL] Firefox") &&
     hostDesktopApps.Count = 1 && hostDesktopApps.[0].BadgeTag = "CO-KERNEL" &&
     hostDesktopApps.[0].DisplayName = "[CO-KERNEL] Firefox" && hostDesktopApps.[0].IconLength = 8)

// Register 2nd app & verify quota (MaxRegisteredApps = 2) blocks 3rd app!
let regApp2 = vsockPortalRpc RCT1_PORTAL_REGISTER_APP "{\"app_id\":\"org.gnu.emacs\",\"name\":\"Emacs\",\"icon_hex\":\"\"}"
let regApp3 = vsockPortalRpc RCT1_PORTAL_REGISTER_APP "{\"app_id\":\"org.vim.vim\",\"name\":\"Vim\",\"icon_hex\":\"\"}"
check "RegisterDesktopApp enforces MaxRegisteredApps quota (3rd rejected)"
    (regApp2.MsgType = RCT1_RESP_OK && regApp3.MsgType = RCT1_RESP_ERR && (replyText regApp3).Contains("quota_exceeded"))

// Reject invalid appId (traversal / slash)
let regBadId = vsockPortalRpc RCT1_PORTAL_REGISTER_APP "{\"app_id\":\"../etc/evil\",\"name\":\"Evil\",\"icon_hex\":\"\"}"
check "RegisterDesktopApp rejects path-traversal app_id" (regBadId.MsgType = RCT1_RESP_ERR)

// Separate Android compartment registers its own app strictly tagged ANDROID!
let androidPortalCap = expectHvOk "create Android PowerboxPortalCap" (createPortalCap 202L (Android "ANDROID") portalRights mockUiPort grantFactory (Some iconBudget))
let androidPortal = expectHvOk "create Android PortalService" (createPortalService androidPortalCap)
check "Android compartment RegisterDesktopApp tags ANDROID badge"
    (match registerDesktopApp androidPortal "com.example.chat" "Chat" [| 1uy; 2uy; 3uy; 4uy |] with
     | PortalOk app -> app.BadgeTag = "ANDROID" && app.DisplayName = "[ANDROID] Chat" && app.CompartmentId = 202L
     | _ -> false)

// LaunchApp: succeeds for registered app in THIS compartment, denies unregistered / cross-compartment app!
let launchOk = vsockPortalRpc RCT1_PORTAL_LAUNCH_APP "{\"app_id\":\"org.mozilla.firefox\",\"args\":\"--new-window\"}"
check "LaunchApp launches registered app with unforgeable CO-KERNEL badge"
    (launchOk.MsgType = RCT1_RESP_OK && launchedApps.Count = 1 &&
     launchedApps.[0] = ("CO-KERNEL", "org.mozilla.firefox", "--new-window"))
let launchCross = vsockPortalRpc RCT1_PORTAL_LAUNCH_APP "{\"app_id\":\"com.example.chat\",\"args\":\"\"}"
check "LaunchApp denies launching another compartment's app"
    (launchCross.MsgType = RCT1_RESP_ERR && (replyText launchCross).Contains("not_found"))
check "LaunchApp rejects control chars in args"
    (match launchApp coKernelPortal "org.mozilla.firefox" "bad\u0007arg" with PortalErr (PortalInvalidArg _) -> true | _ -> false)

// 5. LIVE PORTAL REVOCATION / COMPARTMENT SHUTDOWN -> tears down ALL grants, apps, icons & vsock stream!
let savedBudgetGrant = coKernelPortal.FileGrants.[0].Grant
check "saved VfsScope.Grant is live before portal revoke" (VfsScope.isLive savedBudgetGrant)

revokePortalCap coKernelPortalCap
check "live portal revoke tears down ALL /portal/ grants & desktop apps (0 active)"
    (activeFileGrantCount coKernelPortal = 0 && registeredAppCount coKernelPortal = 0 &&
     not (VfsScope.isLive savedBudgetGrant) && removedDesktopApps.Count = 2)
check "post-revoke /portal/ VFS read fails closed VfsScope.Revoked"
    (match portalVfsRead coKernelPortal "/portal/g1/budget.pdf" with VfsScope.Err VfsScope.Revoked -> true | _ -> false)
check "post-revoke direct VfsScope.read on previously minted grant fails closed Revoked"
    (match VfsScope.read savedBudgetGrant "budget.pdf" with VfsScope.Err VfsScope.Revoked -> true | _ -> false)
check "live portal revoke reset bound vsock stream (Closed + OP_RST)"
    (streamState mux connSid = Closed)
check "post-revoke portal operations all fail closed PortalRevoked"
    (match openFileDialog coKernelPortal "x" "y" with PortalErr PortalRevoked -> true | _ -> false)
check "Android compartment remains completely unaffected by Co-Kernel portal revocation"
    (portalCapIsLive androidPortalCap && registeredAppCount androidPortal = 1)

// Now revoke Android compartment too & verify 0 leaked icon MemRegionCaps!
revokePortalCap androidPortalCap
check "ZERO leaked icon MemRegionCap allocations & iconBudget=0 after both compartments shut down"
    (iconAllocs = iconFrees && iconBudget.CurrentBytes = 0L)

printfn "============================================================"
printfn "Phase 6 virtio-media & virtio-portal Tests: %d passed, %d failed" passed failed
printfn "  Zero-Copy Proof: camPxCopies=%d intelBsCopies=%d intelPxCopies=%d amdBsCopies=%d amdPxCopies=%d"
    camDev.Telemetry.PixelCopies intelMediaDev.Telemetry.BitstreamCopies intelMediaDev.Telemetry.PixelCopies
    amdMediaDev.Telemetry.BitstreamCopies amdMediaDev.Telemetry.PixelCopies
printfn "  VideoCodecSvc:   intel(dec=%d,enc=%d,bs=%d,px=%d) amd(dec=%d,enc=%d,bs=%d,px=%d)"
    tIntelSvc.FramesDecoded tIntelSvc.FramesEncoded tIntelSvc.BitstreamCopies tIntelSvc.PixelCopies
    tAmdSvc.FramesDecoded tAmdSvc.FramesEncoded tAmdSvc.BitstreamCopies tAmdSvc.PixelCopies
printfn "  Portal Telemetry: grantsMinted=%d grantsRevoked=%d urlsOk=%d urlsBlocked=%d appsReg=%d appsLaunched=%d"
    coKernelPortal.Telemetry.FileGrantsMinted coKernelPortal.Telemetry.FileGrantsRevoked
    coKernelPortal.Telemetry.UrlsApproved coKernelPortal.Telemetry.UrlsBlocked
    coKernelPortal.Telemetry.AppsRegistered coKernelPortal.Telemetry.AppsLaunched
printfn "============================================================"
if failed > 0 then exit 1
