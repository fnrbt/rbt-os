[<AutoOpen>]
module GtComp

// ============================================================================
// GT compositor API, server side (track J3).  Spec: GT_COMP_API.txt v1, kernel
// ABI: G4_KERNEL_ABI.txt (G4).
// ============================================================================
// Clients (gpuProc's compositor, G4's kernel test, ...) send typed messages:
//   GT_BO_ALLOC     {hdr; Bytes; Flags; Align}  -> Val = bo (owned by the cid)
//   GT_BO_GGTT      {hdr; Bo}                   -> Val2 = GGTT offset (scanout BO)
//   GT_BO_FREE      {hdr; Bo}                   -> 0
//   GT_KERNEL_LOAD  {hdr; PkgBuf; Bytes}        -> Val = kernel id
//   GT_BATCH        {hdr; N} + N x 256-byte op slots (fill / copy / kernel)
//                                               -> Fence (one for the batch)
// Every request is checked before anything reaches the GPU: handles must be
// the cid's own, surfaces must lie inside their BO, rects are clipped (blits)
// or must lie inside the destination (kernels).  A bad op fails the whole
// request.  Work runs on the client's own contexts in the client's own PPGTT,
// so a faulting or hanging kernel only bans that client.
//
// Engines: fill / copy on bcs0 (XY_FAST_COLOR_BLT, XY_COLOR_BLT for X-tiled
// destinations, XY_FAST_COPY_BLT), kernels on rcs0 (GPGPU_WALKER from a GKP
// package).  A batch that switches engine closes the job on the old engine
// and starts the next with MI_SEMAPHORE_WAIT on the old context's breadcrumb
// (i915 emit_semaphore_wait), so the batch runs in order without CPU help.
// The batch fence is the fence of its last job.

// ---- GKP v1 header dwords (G4, ../gpu docs/gkp.md) ----
let gkpMagic = 0x31504B47
let gkpHSimd = 6
let gkpHLocalX = 8
let gkpHLocalY = 9
let gkpHThreads = 11
let gkpHSlm = 12
let gkpHScratch = 13
let gkpHCross = 15
let gkpHPer = 16
let gkpHIsaOff = 17
let gkpHIsaBytes = 18
let gkpHBindOff = 19
let gkpHBindCount = 20
let gkpHCurbeOff = 21
let gkpHCurbeCount = 22
let gkpHIddOff = 23
let gkpHWalkerSimd = 26
let gkpHRightMask = 27
let gkpHScratchEnc = 28
let gkpHChecksum = 29

// ---- messages (kinds 0x0300-0x03FF, agreed with K) ----
// Layout per K's GLOBALS_DESIGN.md: an 8-byte message header (kind:16 |
// size:16 | layout hash:32), then the fields.  Until fsc's [<Message(kind)>]
// lands (K3/K4), we write the header by hand and view the fields at +8
// (gtMsgFields); afterwards the same structs gain the attribute unchanged.
let GT_BO_ALLOC = 0x0301
let GT_BO_GGTT = 0x0302
let GT_BO_FREE = 0x0303
let GT_KERNEL_LOAD = 0x0304
let GT_BATCH = 0x0305
let GT_OPEN_T = 0x0306              // typed GT_OPEN: Val = cid
let GT_REPLY = 0x0380
let GT_OP_FILL = 1
let GT_OP_COPY = 2
let GT_OP_KERNEL = 3
let GT_BATCH_MAX = 16
let GT_SLOT_BYTES = 256
let GT_FMT_XRGB = 1
let GT_FMT_ARGB = 2
let GT_FMT_RGB565 = 3
let GT_FMT_R8 = 4
let GT_E_ARG = -1
let GT_E_HANDLE = -2
let GT_E_SPACE = -3
let GT_E_BANNED = -4

// Common request fields (first in every GT request, 24 bytes).
[<Struct; RawOverlay>]
type GtHdr = { mutable Cid: int; mutable Tag: int; mutable InFence: int; mutable HPad: int; mutable ReplyRing: int64 }
[<Struct; RawOverlay>]
type GtReqAlloc = { mutable ACid: int; mutable ATag: int; mutable AInFence: int; mutable AHPad: int; mutable AReplyRing: int64
                    mutable Bytes: int; mutable Flags: int; mutable Align: int; mutable APad: int }
[<Struct; RawOverlay>]
type GtReqBo = { mutable BCid: int; mutable BTag: int; mutable BInFence: int; mutable BHPad: int; mutable BReplyRing: int64
                 mutable Bo: int; mutable BPad: int }
[<Struct; RawOverlay>]
type GtReqBoFree = { mutable FrCid: int; mutable FrTag: int; mutable FrInFence: int; mutable FrHPad: int; mutable FrReplyRing: int64
                     mutable FrBo: int; mutable FrPad: int }
[<Struct; RawOverlay>]
type GtReqKLoad = { mutable KCid: int; mutable KTag: int; mutable KInFence: int; mutable KHPad: int; mutable KReplyRing: int64
                    mutable PkgBuf: int64; mutable PkgBytes: int; mutable KPad: int }
// GT_BATCH: these fields, then N op slots of GT_SLOT_BYTES each (K's
// Tail = GtOp: size covers header + fields + N slots; tail at +40).
[<Struct; RawOverlay>]
type GtReqBatch = { mutable QCid: int; mutable QTag: int; mutable QInFence: int; mutable QHPad: int; mutable QReplyRing: int64
                    mutable N: int; mutable QPad: int }
[<Struct; RawOverlay>]
type GtReply = { mutable Status: int; mutable Fence: int; mutable RTag: int; mutable Val: int; mutable Val2: int64 }
let gtReqBatchBytes = 32            // GtReqBatch fields
let gtMsgHdrBytes = 8

// Message helpers: header at the payload start, fields at +8.
let gtMsgFields (m: int) = msgPayload m + gtMsgHdrBytes
let gtMsgKind (m: int) = ptrRead32 (msgPayload m) &&& 0xFFFF
let gtMsgInit (m: int) (kind: int) (bytes: int) =
    ptrWrite32 (msgPayload m) (kind ||| ((bytes &&& 0xFFFF) <<< 16))
    ptrWrite32 (msgPayload m + 4) 0                 // layout hash: filled by fsc once [<Message>] lands
    gtMsgFields m
// Surface view: 7 ints.  Op slots place surfaces at fixed offsets.
[<Struct; RawOverlay>]
type GtSurf = { mutable SBo: int; mutable SOff: int; mutable SPitch: int; mutable SFmt: int
                mutable SW: int; mutable SH: int; mutable STiling: int }
// Op slots (first dword = kind):
//   fill   : Kind, Color, Surf @8, X,Y,RW,RH @36
//   copy   : Kind, Pad, Src @8, Dst @36, SX,SY,DX,DY,RW,RH @64
//   kernel : Kind, Kid, NSurf, Pad, S0..S3 @16 (28 bytes each), X,Y,RW,RH @128, P0..P7 @144
[<Struct; RawOverlay>]
type GtOpFill = { mutable FKind: int; mutable FColor: int
                  mutable FBo: int; mutable FOff: int; mutable FPitch: int; mutable FFmt: int; mutable FW: int; mutable FH: int; mutable FTiling: int
                  mutable FX: int; mutable FY: int; mutable FRW: int; mutable FRH: int }
[<Struct; RawOverlay>]
type GtOpCopyRect = { mutable CSX: int; mutable CSY: int; mutable CDX: int; mutable CDY: int; mutable CRW: int; mutable CRH: int }
[<Struct; RawOverlay>]
type GtOpKernelHdr = { mutable XKind: int; mutable XKid: int; mutable XNSurf: int; mutable XPad: int }
[<Struct; RawOverlay>]
type GtRect = { mutable RX: int; mutable RY: int; mutable RRW: int; mutable RRH: int }

let gtOpCopySrc = 8
let gtOpCopyDst = 36
let gtOpCopyRect = 64
let gtOpFillSurf = 8
let gtOpFillRect = 36
let gtOpKSurf = 16
let gtOpKRect = 128
let gtOpKParams = 144

// ---- GKP packages in memory ----
let gkpA (a: int) (i: int) = ptrRead32 (a + 4 * i)

let gkpFnvMem (a: int) (dwords: int) =
    let mutable h = ((0x811C <<< 16) ||| 0x9DC5)
    let mutable i = 0
    while i < dwords do
        let v = if i = gkpHChecksum then 0 else gkpA a i
        let mutable b = 0
        while b < 4 do
            h <- ((h ^^^ ((v >>> (8 * b)) &&& 0xFF)) * 16777619) &&& gpuM32
            b <- b + 1
        i <- i + 1
    h

let gkpCopyMem (p: int) (off: int) (bytes: int) (dst: int) =
    let mutable i = 0
    while i < bytes / 4 do
        ptrWrite32 (dst + i * 4) (ptrRead32 (p + off + i * 4))
        i <- i + 1

// Kernel sub-slot layout (16 KiB per kernel op inside a scratch slot):
// binding table, surface states (S0..S3, params), params, IDD, CURBE, batch.
let gtsSub = 16384
let gtsBt = 0x40
let gtsSs = 0x100
let gtsPar = 0x400
let gtsIdd = 0x500
let gtsCurbe = 0x600
let gtsCurbeMax = 0x2000
let gtsBatchOff = 0x3000

let gkpCurbeBytes (a: int) = gkpA a gkpHCross * 32 + gkpA a gkpHThreads * gkpA a gkpHPer * 32

let gkpShapeOk (a: int) =
    if gkpA a gkpHLocalX < 1 || gkpA a gkpHLocalY < 1 then 0
    elif gkpA a gkpHThreads < 1 || gkpA a gkpHThreads > 64 then 0
    elif gkpCurbeBytes a > gtsCurbeMax then 0
    else 1

// 1 if `bytes` at CPU address a are a GKP v1 package we can dispatch.
let gkpCheckMem (a: int) (bytes: int) =
    let n = bytes / 4
    if n < 32 || (bytes &&& 3) <> 0 then 0
    elif gkpA a 0 <> gkpMagic || gkpA a 1 <> 1 || gkpA a 2 <> 128 then 0
    elif gkpA a 3 <> bytes then 0
    elif gkpFnvMem a n <> gkpA a gkpHChecksum then 0
    elif gkpA a gkpHIsaOff + gkpA a gkpHIsaBytes > bytes || gkpA a gkpHIsaBytes < 16 then 0
    elif gkpA a gkpHIddOff + 32 > bytes then 0
    elif gkpA a gkpHCurbeOff + 16 * gkpA a gkpHCurbeCount > bytes then 0
    else gkpShapeOk a

// ---- surfaces and rects ----
let gtsBpp (fmt: int) = if fmt = 1 || fmt = 2 then 4 elif fmt = 3 then 2 elif fmt = 4 then 1 else 0

let gtsTiledOk (off: int) (pitch: int) (h: int) (sz: int) =
    if (pitch &&& 511) = 0 && (off &&& 4095) = 0 && off + pitch * ((h + 7) / 8 * 8) <= sz then 1 else 0

let gtsExtentOk (off: int) (pitch: int) (w: int) (h: int) (bpp: int) (tiling: int) (sz: int) =
    if off < 0 || pitch < w * bpp || pitch > 262143 then 0
    elif tiling = 0 then (if off + pitch * (h - 1) + w * bpp <= sz then 1 else 0)
    elif tiling = 1 then gtsTiledOk off pitch h sz
    else 0

// 1 if the surface at `sa` names one of cid's BOs and lies inside it;
// dst32 = 1 requires a 32 bpp surface.
let gtsSurfOk (cid: int) (sa: int) (dst32: int) =
    let mutable s = structAt<GtSurf> sa
    let bpp = gtsBpp s.SFmt
    if gtBoOwned cid s.SBo = 0 then 0
    elif bpp = 0 || (dst32 = 1 && bpp <> 4) then 0
    elif s.SW < 1 || s.SH < 1 || s.SW > 16384 || s.SH > 16384 then 0
    else gtsExtentOk s.SOff s.SPitch s.SW s.SH bpp s.STiling (boSize s.SBo)

// Clipped rect scratch: x, y, w, h (and sx, sy for copies).
let gtsR : int[] = Array.zeroCreate 8

let gtsMin (a: int) (b: int) = if a < b then a else b

// Clip (x,y,w,h) to a W x H surface into gtsR.[0..3]; 1 if non-empty.
let gtsClip (x: int) (y: int) (w: int) (h: int) (sw: int) (sh: int) =
    if x > 65535 || y > 65535 || w > 65535 || h > 65535 then 0
    else
    let x2 = gtsMin (x + w) sw
    let y2 = gtsMin (y + h) sh
    gtsR.[0] <- x
    gtsR.[1] <- y
    gtsR.[2] <- x2 - x
    gtsR.[3] <- y2 - y
    if x2 > x && y2 > y then 1 else 0

// ---- client VAs ----
let gtsVaOf (cid: int) (bo: int) =
    let mutable va = 0
    let mutable i = 0
    while i < gtMapMax do
        if gtMapBo.[cid * gtMapMax + i] = bo then va <- gtMapVa.[cid * gtMapMax + i]
        i <- i + 1
    va

// VA of bo in the client's PPGTT, mapping it on first use (0 = no space).
let gtsVa (cid: int) (bo: int) =
    let va = gtsVaOf cid bo
    if va <> 0 then va else gtCliMap cid bo

// ---- command emitters (client context ring) ----
let gtsPitchField (pitch: int) (tiling: int) = if tiling = 0 then pitch else pitch / 4

// XY_FAST_COLOR_BLT (linear dst, 32 bpp), gen120.xml.
let gtsEmitFastColor (c: int) (va: int) (pitch: int) (x: int) (y: int) (w: int) (h: int) (color: int) =
    gtEmit c ((2 <<< 29) ||| (0x44 <<< 22) ||| (2 <<< 19) ||| 9)
    gtEmit c ((pitch - 1) ||| ((gtMocsWb <<< 1) <<< 21))
    gtEmit c ((y <<< 16) ||| x)
    gtEmit c (((y + h) <<< 16) ||| (x + w))
    gtEmit c (va &&& gpuM32)
    gtEmit c (va >>> 32)
    gtEmit c 0
    gtEmit c (color &&& gpuM32)
    gtEmit c 0
    gtEmit c 0
    gtEmit c 0

// XY_COLOR_BLT for X-tiled destinations (BLT_WRITE_ALPHA|RGB, dst tiled,
// pitch in dwords, ROP PATCOPY 0xF0, 32 bpp).
let gtsEmitColorTiled (c: int) (va: int) (pitch: int) (x: int) (y: int) (w: int) (h: int) (color: int) =
    gtEmit c ((2 <<< 29) ||| (0x50 <<< 22) ||| (3 <<< 20) ||| (1 <<< 11) ||| 5)
    gtEmit c ((3 <<< 24) ||| (0xF0 <<< 16) ||| (pitch / 4))
    gtEmit c ((y <<< 16) ||| x)
    gtEmit c (((y + h) <<< 16) ||| (x + w))
    gtEmit c (va &&& gpuM32)
    gtEmit c (va >>> 32)
    gtEmit c (color &&& gpuM32)

// XY_FAST_COPY_BLT, 32 bpp; tiling 0 linear / 1 X for either side.
let gtsEmitFastCopy (c: int) (sva: int) (spitch: int) (st: int) (sx: int) (sy: int)
                    (dva: int) (dpitch: int) (dt: int) (dx: int) (dy: int) (w: int) (h: int) =
    gtEmit c ((2 <<< 29) ||| (0x42 <<< 22) ||| (st <<< 20) ||| (dt <<< 13) ||| 8)
    gtEmit c ((3 <<< 24) ||| gtsPitchField dpitch dt)
    gtEmit c ((dy <<< 16) ||| dx)
    gtEmit c (((dy + h) <<< 16) ||| (dx + w))
    gtEmit c (dva &&& gpuM32)
    gtEmit c (dva >>> 32)
    gtEmit c ((sy <<< 16) ||| sx)
    gtEmit c (gtsPitchField spitch st)
    gtEmit c (sva &&& gpuM32)
    gtEmit c (sva >>> 32)

// ---- validation of one op slot; 1 = ok ----
let gtsCheckFill (cid: int) (a: int) =
    if gtsSurfOk cid (a + gtOpFillSurf) 1 = 0 then 0
    else
    let mutable r = structAt<GtRect> (a + gtOpFillRect)
    if r.RX > 65535 || r.RY > 65535 || r.RRW > 65535 || r.RRH > 65535 then 0 else 1

let gtsCheckCopy (cid: int) (a: int) =
    let mutable s = structAt<GtSurf> (a + gtOpCopySrc)
    let mutable d = structAt<GtSurf> (a + gtOpCopyDst)
    if gtsSurfOk cid (a + gtOpCopySrc) 1 = 0 || gtsSurfOk cid (a + gtOpCopyDst) 1 = 0 then 0
    elif s.STiling > 1 || d.STiling > 1 then 0
    else
    let mutable r = structAt<GtOpCopyRect> (a + gtOpCopyRect)
    if r.CSX > 65535 || r.CSY > 65535 || r.CDX > 65535 || r.CDY > 65535 || r.CRW > 65535 || r.CRH > 65535 then 0 else 1

let gtsKernelOk (cid: int) (kid: int) =
    if kid < 1 || kid > gtKMax then 0
    elif gtKCid.[kid - 1] <> cid then 0
    else 1

let gtsCheckKSurfs (cid: int) (a: int) (n: int) =
    let mutable ok = 1
    let mutable i = 0
    while i < n do
        // ABI v0.2: any format (1-4) on any kernel surface (R8 destinations too)
        if gtsSurfOk cid (a + gtOpKSurf + 28 * i) 0 = 0 then ok <- 0
        i <- i + 1
    ok

let gtsCheckKernel (cid: int) (a: int) =
    let mutable k = structAt<GtOpKernelHdr> a
    let mutable d = structAt<GtSurf> (a + gtOpKSurf)
    let mutable r = structAt<GtRect> (a + gtOpKRect)
    if gtsKernelOk cid k.XKid = 0 || k.XNSurf < 1 || k.XNSurf > 4 then 0
    elif gtsCheckKSurfs cid a k.XNSurf = 0 then 0
    elif r.RRW < 1 || r.RRH < 1 || r.RX > 65535 || r.RY > 65535 || r.RRW > 65535 || r.RRH > 65535 then 0
    elif r.RX + r.RRW > d.SW || r.RY + r.RRH > d.SH then 0
    else 1

let gtsCheckOp (cid: int) (a: int) =
    let kind = ptrRead32 a
    if kind = GT_OP_FILL then gtsCheckFill cid a
    elif kind = GT_OP_COPY then gtsCheckCopy cid a
    elif kind = GT_OP_KERNEL then gtsCheckKernel cid a
    else 0

let gtsEngOf (a: int) = if ptrRead32 a = GT_OP_KERNEL then GT_RCS else GT_BCS

// ---- per-client scratch (kernel state + batches) ----
// Slot for this batch: CPU address (gtsScr.[0]) and VA (gtsScr.[1]).
let gtsScr : int[] = Array.zeroCreate 2

let gtsScrEnsure (cid: int) =
    if gtScrBo.[cid] <> 0 then 1
    else
    let bo = boCreateSys gtDev (gtScrSlots * gtScrSlotBytes) BO_SYS
    if bo = 0 then 0
    else
    let va = gtCliMap cid bo
    if va = 0 then
        boRelease bo
        0
    else
    gtScrBo.[cid] <- bo
    gtScrVa.[cid] <- va
    let mutable i = 0
    while i < gtScrSlots do
        gtScrFence.[cid * gtScrSlots + i] <- 0
        i <- i + 1
    1

// Take the next slot if its last batch is done; -1 = all busy.
let gtsScrTake (cid: int) =
    let s = gtScrNext.[cid]
    if gpuFenceDone gtScrFence.[cid * gtScrSlots + s] = 0 then -1
    else
    gtScrNext.[cid] <- (s + 1) % gtScrSlots
    gtsScr.[0] <- boCpuAddrAt gtScrBo.[cid] (s * gtScrSlotBytes)
    gtsScr.[1] <- gtScrVa.[cid] + s * gtScrSlotBytes
    s

// ---- kernel sub-batch ----
let gtsEP : int[] = Array.zeroCreate 1
let gtsE (b: int) (v: int) =
    ptrWrite32 (b + gtsEP.[0]) v
    gtsEP.[0] <- gtsEP.[0] + 4
let gtsE64 (b: int) (v: int) =
    gtsE b (v &&& gpuM32)
    gtsE b (v >>> 32)

// RAW SURFTYPE_BUFFER RENDER_SURFACE_STATE for `bytes` at va.
let gtsSurfBuffer (ss: int) (va: int) (bytes: int) =
    memzero ss 64
    let sz = bytes - 1
    ptrWrite32 ss ((4 <<< 29) ||| (0x1FF <<< 18))
    ptrWrite32 (ss + 4) ((gtMocsWb <<< 1) <<< 24)
    ptrWrite32 (ss + 8) ((sz &&& 0x7F) ||| (((sz >>> 7) &&& 0x3FFF) <<< 16))
    ptrWrite32 (ss + 12) (((sz >>> 21) &&& 0x7FF) <<< 21)
    ptrWrite32 (ss + 32) (va &&& gpuM32)
    ptrWrite32 (ss + 36) (va >>> 32)

let gtsPipeControl (b: int) (flags: int) =
    gtsE b PIPE_CONTROL6
    gtsE b flags
    gtsE b 0
    gtsE b 0
    gtsE b 0
    gtsE b 0

let gtsSba (b: int) (stateVa: int) (isaVa: int) =
    let size = (0xFFFFF <<< 12) ||| 1
    gtsE b (0x61010000 ||| 20)
    gtsE64 b 1
    gtsE b 0
    gtsE64 b (stateVa ||| 1)                       // surface state base
    gtsE64 b (stateVa ||| 1)                       // dynamic state base
    gtsE64 b 1
    gtsE64 b (isaVa ||| 1)                         // instruction base
    gtsE b size
    gtsE b size
    gtsE b size
    gtsE b size
    gtsE64 b 0
    gtsE b 0
    gtsE64 b 0
    gtsE b 0

let gtsVfeCurbeIdd (b: int) (p: int) (curbeBytes: int) =
    gtsE b (0x70000000 ||| 7)                      // MEDIA_VFE_STATE
    gtsE b (gkpA p gkpHScratchEnc)
    gtsE b 0
    gtsE b (((96 * 7 - 1) <<< 16) ||| (2 <<< 8))
    gtsE b 0
    gtsE b ((2 <<< 16) ||| ((curbeBytes + 31) / 32))
    gtsE b 0
    gtsE b 0
    gtsE b 0
    gtsE b (0x70010000 ||| 2)                      // MEDIA_CURBE_LOAD
    gtsE b 0
    gtsE b curbeBytes
    gtsE b gtsCurbe
    gtsE b (0x70020000 ||| 2)                      // MEDIA_INTERFACE_DESCRIPTOR_LOAD
    gtsE b 0
    gtsE b 32
    gtsE b gtsIdd

let gtsWalker (b: int) (p: int) (gx: int) (gy: int) =
    gtsE b (0x71050000 ||| 13)                     // GPGPU_WALKER
    gtsE b 0
    gtsE b 0
    gtsE b 0
    gtsE b (((gkpA p gkpHWalkerSimd) <<< 30) ||| (gkpA p gkpHThreads - 1))
    gtsE b 0
    gtsE b 0
    gtsE b gx
    gtsE b 0
    gtsE b 0
    gtsE b gy
    gtsE b 0
    gtsE b 1
    gtsE b (gkpA p gkpHRightMask)
    gtsE b gpuM32
    gtsE b 0x70040000                              // MEDIA_STATE_FLUSH
    gtsE b 0

// Dispatch batch at sc + gtsBatchOff; returns its length.
let gtsBuildBatch (sc: int) (sv: int) (p: int) (isaVa: int) (gx: int) (gy: int) (curbeBytes: int) =
    let b = sc + gtsBatchOff
    gtsEP.[0] <- 0
    gtsE b 0x69040302                              // PIPELINE_SELECT GPGPU
    gtsPipeControl b ((1 <<< 20) ||| (1 <<< 11) ||| (1 <<< 2) ||| (1 <<< 10))
    gtsSba b sv isaVa
    gtsVfeCurbeIdd b p curbeBytes
    gtsWalker b p gx gy
    gtsPipeControl b ((1 <<< 20) ||| (1 <<< 5))    // CS stall | DC flush
    gtsE b MI_BB_END
    gtsE b 0
    gtsEP.[0]

// CURBE from the package's entries (KIND 1 = per-thread thread index).
let gtsBuildCurbe (c: int) (p: int) =
    let cross = gkpA p gkpHCross * 32
    let per = gkpA p gkpHPer * 32
    let threads = gkpA p gkpHThreads
    let total = cross + threads * per
    memzero c total
    let n = gkpA p gkpHCurbeCount
    let bas = gkpA p gkpHCurbeOff / 4
    let mutable k = 0
    while k < n do
        if gkpA p (bas + 4 * k) = 1 && gkpA p (bas + 4 * k + 2) = 1 then
            let off = gkpA p (bas + 4 * k + 1)
            let mutable t = 0
            while t < threads do
                ptrWrite32 (c + cross + t * per + off) t
                t <- t + 1
        k <- k + 1
    total

// Surface i of a kernel op: bind S_i (or S0 when unused) at BTI i.
let gtsBindSurf (cid: int) (a: int) (sc: int) (i: int) (n: int) =
    let mutable s = structAt<GtSurf> (a + gtOpKSurf + 28 * (if i < n then i else 0))
    let va = gtsVa cid s.SBo
    gtsSurfBuffer (sc + gtsSs + i * 64) (va + s.SOff) (boSize s.SBo - s.SOff)
    ptrWrite32 (sc + gtsBt + i * 4) (gtsSs + i * 64)
    va

// PARAMS (BTI 4, 32 dwords): rect, per-surface pitch, Fmt|tiling<<8, W|H<<16, P0..P7.
let gtsWriteParams (a: int) (pa: int) (n: int) =
    memzero pa 128
    let mutable k = 0
    while k < 4 do
        ptrWrite32 (pa + k * 4) (ptrRead32 (a + gtOpKRect + k * 4))
        k <- k + 1
    let mutable i = 0
    while i < n do
        let mutable s = structAt<GtSurf> (a + gtOpKSurf + 28 * i)
        ptrWrite32 (pa + 16 + i * 4) s.SPitch
        ptrWrite32 (pa + 32 + i * 4) (s.SFmt ||| (s.STiling <<< 8))
        ptrWrite32 (pa + 48 + i * 4) (s.SW ||| (s.SH <<< 16))
        i <- i + 1
    let mutable q = 0
    while q < 8 do
        ptrWrite32 (pa + 64 + q * 4) (ptrRead32 (a + gtOpKParams + q * 4))
        q <- q + 1

// Build state + batch for kernel op `a` in sub-slot (sc, sv); returns the
// batch VA, 0 on failure (VA space).
let gtsKernelBuild (cid: int) (a: int) (sc: int) (sv: int) =
    let mutable k = structAt<GtOpKernelHdr> a
    let mutable r = structAt<GtRect> (a + gtOpKRect)
    let kid = k.XKid - 1
    let p = bufAddr gtKPkg.[kid]
    let n = k.XNSurf
    memzero sc gtsBatchOff
    let mutable ok = 1
    let mutable i = 0
    while i < 4 do
        if gtsBindSurf cid a sc i n = 0 then ok <- 0
        i <- i + 1
    gtsWriteParams a (sc + gtsPar) n
    gtsSurfBuffer (sc + gtsSs + 4 * 64) (sv + gtsPar) 128
    ptrWrite32 (sc + gtsBt + 16) (gtsSs + 4 * 64)
    let curbe = gtsBuildCurbe (sc + gtsCurbe) p
    gkpCopyMem p (gkpA p gkpHIddOff) 32 (sc + gtsIdd)
    ptrWrite32 (sc + gtsIdd) 0                     // KSP: ISA at offset 0
    ptrWrite32 (sc + gtsIdd + 4) 0
    ptrWrite32 (sc + gtsIdd + 16) (((ptrRead32 (sc + gtsIdd + 16)) &&& 0x1F) ||| (gtsBt &&& 0xFFE0))
    let lx = gkpA p gkpHLocalX
    let ly = gkpA p gkpHLocalY
    let _ = gtsBuildBatch sc sv p gtKIsaVa.[kid] ((r.RRW + lx - 1) / lx) ((r.RRH + ly - 1) / ly) curbe
    if ok = 0 then 0 else sv + gtsBatchOff

// ============================================================================
// Request handlers (run in the GT proc).  Each fills gtsRep: status, fence,
// val, val2.
// ============================================================================
let gtsRep : int[] = Array.zeroCreate 4
let gtsSet (st: int) (f: int) (v: int) (v2: int) =
    gtsRep.[0] <- st
    gtsRep.[1] <- f
    gtsRep.[2] <- v
    gtsRep.[3] <- v2

// GT_BO_ALLOC: SYS memory (chunked above 2 MiB), zeroed; SCANOUT BOs get a
// GGTT binding at once (pinned for the BO's life).
let gtsBoGgttBind (bo: int) =
    let pages = boSize bo / 4096
    let gfx = gtGgttFind pages
    if gfx = 0 then 0
    else
    gtGgttMark gfx pages 1
    gtGgttUsed <- gtGgttUsed + pages
    let mutable p = 0
    while p < pages do
        let run = boRunBytes bo (p * 4096) / 4096
        let n = gtsMin run (pages - p)
        intelGgttMap (gfx + p * 4096) (boDmaAddr bo (p * 4096)) n
        p <- p + n
    intelGgttFlush ()
    boPin bo
    let i = gtBoIdx bo
    gtBoGgtt.[i] <- gfx
    gtBoGgttPages.[i] <- pages
    gfx

let gtsAlloc (f: int) =
    let mutable q = structAt<GtReqAlloc> f
    let cid = q.ACid
    let bytes = (q.Bytes + 4095) &&& ~~~4095
    if gtCliOk cid = 0 then gtsSet GT_E_HANDLE 0 0 0
    elif bytes < 4096 || bytes > 64 * 1048576 then gtsSet GT_E_ARG 0 0 0
    else
    let scan = (q.Flags &&& BO_SCANOUT) <> 0
    let bo = boCreateSys gtDev bytes (BO_SYS ||| (q.Flags &&& BO_SCANOUT))
    if bo = 0 then gtsSet GT_E_SPACE 0 0 0
    else
    gtBoAdopt cid bo
    if scan then boSetField bo boOCache BO_CACHE_UC
    if scan && gtsBoGgttBind bo = 0 then
        gtBoDrop bo
        gtsSet GT_E_SPACE 0 0 0
    else gtsSet 0 0 bo 0

let gtsGgtt (f: int) =
    let mutable q = structAt<GtReqBo> f
    if gtBoOwned q.BCid q.Bo = 0 then gtsSet GT_E_HANDLE 0 0 0
    else
    let g = gtBoGgtt.[gtBoIdx q.Bo]
    if g = 0 then gtsSet GT_E_ARG 0 0 -1 else gtsSet 0 0 0 g

let gtsFree (f: int) =
    let mutable q = structAt<GtReqBoFree> f
    if gtBoOwned q.FrCid q.FrBo = 0 then gtsSet GT_E_HANDLE 0 0 0
    else
    let _ = gtCliUnmap q.FrCid q.FrBo
    gtBoDrop q.FrBo
    gtsSet 0 0 0 0

// GT_KERNEL_LOAD: the package arrives in a buf (handle transferred to us).
let gtsKFree () =
    let mutable r = -1
    let mutable k = 0
    while k < gtKMax do
        if r < 0 && gtKCid.[k] = 0 then r <- k
        k <- k + 1
    r

let gtsKInstall (cid: int) (k: int) (p: int) (bytes: int) =
    let pk = bufAlloc bytes
    let isaBytes = gkpA p gkpHIsaBytes
    let isa = boCreateSys gtDev ((isaBytes + 4095) &&& ~~~4095) BO_SYS
    if pk = 0 || isa = 0 then
        if pk <> 0 then bufRelease pk
        if isa <> 0 then boRelease isa
        0
    else
    gkpCopyMem p 0 bytes (bufAddr pk)
    gkpCopyMem p (gkpA p gkpHIsaOff) isaBytes (boCpuAddrAt isa 0)
    boCpuFlush isa
    let va = gtCliMap cid isa
    if va = 0 then
        bufRelease pk
        boRelease isa
        0
    else
    gtKCid.[k] <- cid
    gtKIsa.[k] <- isa
    gtKIsaVa.[k] <- va
    gtKPkg.[k] <- pk
    k + 1

let gtsKLoad (f: int) =
    let mutable q = structAt<GtReqKLoad> f
    let cid = q.KCid
    let h = int q.PkgBuf
    let bytes = q.PkgBytes
    if gtCliOk cid = 0 then gtsSet GT_E_HANDLE 0 0 0
    elif bufValid h = 0 then gtsSet GT_E_HANDLE 0 0 0
    else
    let ok = if bytes > 0 && bytes <= bufCap h then gkpCheckMem (bufAddr h) bytes else 0
    let k = gtsKFree ()
    let kid = if ok = 1 && k >= 0 then gtsKInstall cid k (bufAddr h) bytes else 0
    bufRelease h
    if ok = 0 then gtsSet GT_E_ARG 0 0 0
    elif kid = 0 then gtsSet GT_E_SPACE 0 0 0
    else gtsSet 0 0 kid 0

// ---- GT_BATCH ----
let gtsJob : int[] = Array.zeroCreate 4     // current job, its ctx, last fence, engine

let gtsHoldSurf (cid: int) (j: int) (sa: int) =
    let mutable s = structAt<GtSurf> sa
    gtJobHold j s.SBo 0 0

let gtsEmitFill (cid: int) (c: int) (j: int) (a: int) =
    let mutable s = structAt<GtSurf> (a + gtOpFillSurf)
    let mutable r = structAt<GtRect> (a + gtOpFillRect)
    if gtsClip r.RX r.RY r.RRW r.RRH s.SW s.SH = 1 then
        let va = gtsVa cid s.SBo + s.SOff
        gtJobHold j s.SBo 0 0
        let color = ptrRead32 (a + 4)
        if s.STiling = 0 then gtsEmitFastColor c va s.SPitch gtsR.[0] gtsR.[1] gtsR.[2] gtsR.[3] color
        else gtsEmitColorTiled c va s.SPitch gtsR.[0] gtsR.[1] gtsR.[2] gtsR.[3] color

// Copy clip: dst rect to D, src rect to S, shifting the other side along.
let gtsClipCopy (a: int) =
    let mutable s = structAt<GtSurf> (a + gtOpCopySrc)
    let mutable d = structAt<GtSurf> (a + gtOpCopyDst)
    let mutable r = structAt<GtOpCopyRect> (a + gtOpCopyRect)
    let w0 = gtsMin r.CRW (gtsMin (d.SW - gtsMin r.CDX d.SW) (s.SW - gtsMin r.CSX s.SW))
    let h0 = gtsMin r.CRH (gtsMin (d.SH - gtsMin r.CDY d.SH) (s.SH - gtsMin r.CSY s.SH))
    gtsR.[0] <- r.CDX
    gtsR.[1] <- r.CDY
    gtsR.[2] <- w0
    gtsR.[3] <- h0
    gtsR.[4] <- r.CSX
    gtsR.[5] <- r.CSY
    if w0 > 0 && h0 > 0 then 1 else 0

let gtsEmitCopy (cid: int) (c: int) (j: int) (a: int) =
    let mutable s = structAt<GtSurf> (a + gtOpCopySrc)
    let mutable d = structAt<GtSurf> (a + gtOpCopyDst)
    if gtsClipCopy a = 1 then
        let sva = gtsVa cid s.SBo + s.SOff
        let dva = gtsVa cid d.SBo + d.SOff
        gtJobHold j s.SBo 0 0
        gtJobHold j d.SBo 0 0
        gtsEmitFastCopy c sva s.SPitch s.STiling gtsR.[4] gtsR.[5] dva d.SPitch d.STiling gtsR.[0] gtsR.[1] gtsR.[2] gtsR.[3]

let gtsEmitKernel (cid: int) (c: int) (j: int) (a: int) (i: int) =
    let sc = gtsScr.[0] + i * gtsSub
    let sv = gtsScr.[1] + i * gtsSub
    let bva = gtsKernelBuild cid a sc sv
    let mutable k = structAt<GtOpKernelHdr> a
    let mutable n = 0
    while n < k.XNSurf do
        gtsHoldSurf cid j (a + gtOpKSurf + 28 * n)
        n <- n + 1
    gtJobHold j gtKIsa.[k.XKid - 1] 0 0
    gtJobHold j gtScrBo.[cid] 0 0
    if bva <> 0 then
        gtEmit c MI_ARB_CHECK
        gtEmit c MI_BB_START_PPGTT
        gtEmit c (bva &&& gpuM32)
        gtEmit c (bva >>> 32)

// Start a job on engine e for cid (state in gtsJob).
let gtsJobStart (cid: int) (e: int) =
    let c = gtCliCtx.[cid * 2 + e]
    let j = gtJobNew c
    gtsJob.[0] <- j
    gtsJob.[1] <- c
    gtsJob.[3] <- e
    j

let gtsJobEnd () =
    let f = gtJobClose gtsJob.[0] gtsJob.[1]
    gtsJob.[2] <- f
    gtsJob.[0] <- -1
    f

let gtsEmitOp (cid: int) (a: int) (i: int) =
    let kind = ptrRead32 a
    let c = gtsJob.[1]
    let j = gtsJob.[0]
    if kind = GT_OP_FILL then gtsEmitFill cid c j a
    elif kind = GT_OP_COPY then gtsEmitCopy cid c j a
    else gtsEmitKernel cid c j a i

// Map every surface of the batch in the client's PPGTT before any job is
// kicked (then one TLB invalidate covers them).  1 = ok.
let gtsMapSurf (cid: int) (sa: int) =
    let mutable s = structAt<GtSurf> sa
    if gtsVa cid s.SBo = 0 then 0 else 1

let gtsPremapOp (cid: int) (a: int) =
    let kind = ptrRead32 a
    if kind = GT_OP_FILL then gtsMapSurf cid (a + gtOpFillSurf)
    elif kind = GT_OP_COPY then gtsMapSurf cid (a + gtOpCopySrc) &&& gtsMapSurf cid (a + gtOpCopyDst)
    else
    let n = ptrRead32 (a + 8)
    let mutable ok = 1
    let mutable i = 0
    while i < n do
        ok <- ok &&& gtsMapSurf cid (a + gtOpKSurf + 28 * i)
        i <- i + 1
    ok

let gtsPremap (cid: int) (ops: int) (n: int) =
    let mutable ok = 1
    let mutable i = 0
    while i < n do
        ok <- ok &&& gtsPremapOp cid (ops + i * GT_SLOT_BYTES)
        i <- i + 1
    if gtVmTlbDirty = 1 then
        gtUnpark ()
        gtTlbInvalidate ()
    ok

// Pre-flight: every op valid, rings have room, contexts not banned, and a
// scratch slot is free when the batch has kernels.  0 = ok, else an error.
let gtsBatchCheck (cid: int) (ops: int) (n: int) =
    let mutable bad = 0
    let mutable kern = 0
    let mutable i = 0
    while i < n do
        if gtsCheckOp cid (ops + i * GT_SLOT_BYTES) = 0 then bad <- 1
        if ptrRead32 (ops + i * GT_SLOT_BYTES) = GT_OP_KERNEL then kern <- 1
        i <- i + 1
    let cb = gtCliCtx.[cid * 2 + GT_BCS]
    let cr = gtCliCtx.[cid * 2 + GT_RCS]
    if bad = 1 then GT_E_ARG
    elif gtCtxBanned.[cb] = 1 || gtCtxBanned.[cr] = 1 then GT_E_BANNED
    elif kern = 1 && gtsScrEnsure cid = 0 then GT_E_SPACE
    elif kern = 1 && gtsScrTake cid < 0 then GT_E_SPACE
    else 0

let gtsHasKernel (ops: int) (n: int) =
    let mutable r = 0
    let mutable i = 0
    while i < n do
        if ptrRead32 (ops + i * GT_SLOT_BYTES) = GT_OP_KERNEL then r <- 1
        i <- i + 1
    r

// ---- batch sequencing ----
// A batch runs as per-engine parts: consecutive ops on one engine form one
// job; the next part is submitted only after the previous one completed
// without error (the GT proc does the ordering, i915-style dependency
// tracking).  The client gets one fence on its batch timeline (software,
// signalled here): it signals when the last part is done, and it signals
// with an error if ANY part (or the InFence) failed; the parts not yet
// submitted are dropped.  A failed batch bans the batch timeline, so the
// client's later queued batches fail too (i915 context ban); the client's
// next batch gets a fresh timeline unless its contexts are banned.
let gtsQMax = 4
// Test knob (self-test only, set at boot when opt/fsc/gttest is present):
// the next part starts with a PPGTT store to an unmapped VA, i.e. a real
// page fault on that engine (GT_TEST_FAULT, old protocol op 15).
let GT_TEST_FAULT = 15
let mutable gtsTestKnob = 0
let mutable gtsInjectFault = 0
let gtsQBuf : int[] = Array.zeroCreate 64       // cid*4 + k: buf with the op slots
let gtsQN : int[] = Array.zeroCreate 64
let gtsQNext : int[] = Array.zeroCreate 64
let gtsQWait : int[] = Array.zeroCreate 64      // fence the next step waits for
let gtsQFence : int[] = Array.zeroCreate 64     // the batch fence
let gtsQScr : int[] = Array.zeroCreate 64       // scratch slot CPU address / VA
let gtsQScrVa : int[] = Array.zeroCreate 64
let gtsQHead : int[] = Array.zeroCreate 16
let gtsQCount : int[] = Array.zeroCreate 16
let gtsBtl : int[] = Array.zeroCreate 16        // batch timeline per cid
let mutable gtsBtlPage = 0                      // breadcrumbs (64 bytes per cid)
let mutable gtsBatchErrors = 0

let gtsTlBanned (tl: int) = if kRd32 (fenceTlE tl) 16 <> 0 then 1 else 0

let gtsBtlFor (cid: int) =
    if gtsBtlPage = 0 then
        let h = bufAlloc 4096
        if h <> 0 then
            gtsBtlPage <- bufAddr h
            memzero gtsBtlPage 4096
    if gtsBtlPage <> 0 && (gtsBtl.[cid] = 0 || gtsTlBanned gtsBtl.[cid] = 1) then
        gtsBtl.[cid] <- fenceTimelineNew gtDev (kptrOf (int64 (gtsBtlPage + cid * 64)))
    gtsBtl.[cid]

let boRefAdj (bo: int) (d: int) = if d > 0 then boRetain bo else boRelease bo

// BO references a queued batch holds (surfaces + kernel ISAs) until it ends.
let gtsRefOp (a: int) (d: int) =
    let kind = ptrRead32 a
    if kind = GT_OP_FILL then boRefAdj (ptrRead32 (a + gtOpFillSurf)) d
    elif kind = GT_OP_COPY then
        boRefAdj (ptrRead32 (a + gtOpCopySrc)) d
        boRefAdj (ptrRead32 (a + gtOpCopyDst)) d
    else
    let n = ptrRead32 (a + 8)
    let mutable i = 0
    while i < n do
        boRefAdj (ptrRead32 (a + gtOpKSurf + 28 * i)) d
        i <- i + 1
    boRefAdj gtKIsa.[ptrRead32 (a + 4) - 1] d

let gtsRefOps (ops: int) (n: int) (d: int) =
    let mutable i = 0
    while i < n do
        gtsRefOp (ops + i * GT_SLOT_BYTES) d
        i <- i + 1

let gtsQPop (cid: int) =
    let e = cid * gtsQMax + gtsQHead.[cid]
    let h = gtsQBuf.[e]
    gtsRefOps (bufAddr h) gtsQN.[e] (-1)
    bufRelease h
    gtsQBuf.[e] <- 0
    gtsQHead.[cid] <- (gtsQHead.[cid] + 1) % gtsQMax
    gtsQCount.[cid] <- gtsQCount.[cid] - 1

// Fail the head batch and everything queued behind it.
let gtsQFail (cid: int) =
    let e = cid * gtsQMax + gtsQHead.[cid]
    gtsBatchErrors <- gtsBatchErrors + 1
    fenceTimelineBan gtsBtl.[cid] (fenceSeq gtsQFence.[e])
    while gtsQCount.[cid] > 0 do gtsQPop cid

// Submit the next part of the head batch: ops from Next on one engine.
// 1 = submitted, 0 = no room yet (retry later), -1 = failed.
let gtsPartEnd (ops: int) (n: int) (i0: int) =
    let e = gtsEngOf (ops + i0 * GT_SLOT_BYTES)
    let mutable i = i0
    while i < n && gtsEngOf (ops + i * GT_SLOT_BYTES) = e do i <- i + 1
    i

let gtsPartEmit (cid: int) (ops: int) (i0: int) (i1: int) =
    let mutable i = i0
    while i < i1 do
        gtsEmitOp cid (ops + i * GT_SLOT_BYTES) i
        i <- i + 1

let gtsPart (cid: int) (e: int) =
    let ops = bufAddr gtsQBuf.[e]
    let n = gtsQN.[e]
    let i0 = gtsQNext.[e]
    let i1 = gtsPartEnd ops n i0
    let eng = gtsEngOf (ops + i0 * GT_SLOT_BYTES)
    let c = gtCliCtx.[cid * 2 + eng]
    if gtCtxBanned.[c] = 1 then -1
    elif gtRingSpace c < 2048 then 0
    elif gtsPremap cid (ops + i0 * GT_SLOT_BYTES) (i1 - i0) = 0 then -1
    elif gtsJobStart cid eng < 0 then 0
    else
    gtsScr.[0] <- gtsQScr.[e]
    gtsScr.[1] <- gtsQScrVa.[e]
    gtUnpark ()
    if gtsInjectFault = 1 then
        gtsInjectFault <- 0
        gtEmit c ((0x20 <<< 23) ||| 2)              // MI_STORE_DATA_IMM, PPGTT
        gtEmit c 0
        gtEmit c 256                               // VA 1 << 40: never mapped
        gtEmit c 0xFA17
    gtsPartEmit cid ops i0 i1
    gtsQWait.[e] <- gtsJobEnd ()
    gtsQNext.[e] <- i1
    1

// Advance cid's queue as far as possible; 1 = still has work queued.
let gtsQStep (cid: int) =
    let e = cid * gtsQMax + gtsQHead.[cid]
    let w = gtsQWait.[e]
    if w <> 0 && gpuFenceDone w = 0 then 0
    elif w <> 0 && gpuFenceError w = 1 then
        gtsQFail cid
        0
    elif gtsQNext.[e] < gtsQN.[e] then
        let r = gtsPart cid e
        if r < 0 then gtsQFail cid
        if r = 1 then 1 else 0
    else
        fenceTimelineSignalTo gtsBtl.[cid] (fenceSeq gtsQFence.[e])
        gtsQPop cid
        1

let gtsQPoll (cid: int) =
    if gtCliOk cid = 0 || gtCloseCid.[cid] = 1 then
        if gtsQCount.[cid] > 0 then gtsQFail cid
    else
    let mutable go = 1
    while go = 1 && gtsQCount.[cid] > 0 do
        go <- gtsQStep cid

let gtsQPollAll () =
    let mutable cid = 1
    while cid < gtCliMax do
        if gtsQCount.[cid] > 0 then gtsQPoll cid
        cid <- cid + 1

let gtsQBusy () =
    let mutable r = 0
    let mutable cid = 1
    while cid < gtCliMax do
        if gtsQCount.[cid] > 0 then r <- 1
        cid <- cid + 1
    r

// Queue a validated batch; returns its fence (< 0 = error).
let gtsEnqueue (cid: int) (ops: int) (n: int) (inFence: int) (kern: int) =
    let tl = gtsBtlFor cid
    let h = if tl <> 0 && gtsQCount.[cid] < gtsQMax then bufAlloc (n * GT_SLOT_BYTES) else 0
    if h = 0 then GT_E_SPACE
    else
    gkpCopyMem ops 0 (n * GT_SLOT_BYTES) (bufAddr h)
    gtsRefOps (bufAddr h) n 1
    let e = cid * gtsQMax + (gtsQHead.[cid] + gtsQCount.[cid]) % gtsQMax
    let f = fenceNext tl
    gtsQBuf.[e] <- h
    gtsQN.[e] <- n
    gtsQNext.[e] <- 0
    gtsQWait.[e] <- inFence
    gtsQFence.[e] <- f
    gtsQScr.[e] <- gtsScr.[0]
    gtsQScrVa.[e] <- gtsScr.[1]
    gtsQCount.[cid] <- gtsQCount.[cid] + 1
    if kern = 1 then
        gtScrFence.[cid * gtScrSlots + ((gtScrNext.[cid] + gtScrSlots - 1) % gtScrSlots)] <- f
    gtsQPoll cid
    f

let gtsBatch (f: int) (msgBytes: int) =
    let mutable q = structAt<GtReqBatch> f
    let cid = q.QCid
    let n = q.N
    let ops = f + gtReqBatchBytes
    if gtCliOk cid = 0 then gtsSet GT_E_HANDLE 0 0 0
    elif n < 1 || n > GT_BATCH_MAX || gtReqBatchBytes + n * GT_SLOT_BYTES + gtMsgHdrBytes > msgBytes then gtsSet GT_E_ARG 0 0 0
    elif gtsQCount.[cid] >= gtsQMax then gtsSet GT_E_SPACE 0 0 0
    else
    let chk = gtsBatchCheck cid ops n
    if chk <> 0 then gtsSet chk 0 0 0
    else
    let r = gtsEnqueue cid ops n q.QInFence (gtsHasKernel ops n)
    if r < 0 then gtsSet r 0 0 0 else gtsSet 0 r 0 0

// Serve one GT compositor request; returns 1 if `m` was one.
let gtsReply (ring: int) (tag: int) =
    let r = msgAlloc 32
    if r > 0 then
        let rf = gtMsgInit r GT_REPLY 32
        let mutable p = structAt<GtReply> rf
        p.Status <- gtsRep.[0]
        p.Fence <- gtsRep.[1]
        p.RTag <- tag
        p.Val <- gtsRep.[2]
        p.Val2 <- int64 gtsRep.[3]
        if ringTryWriteWake ring r <> 1 then msgRelease r

// Size from the message header, capped by the allocation.
let gtsMsgLen (m: int) = gtsMin ((ptrRead32 (msgPayload m) >>> 16) &&& 0xFFFF) (msgSize m)

let gtsServe (m: int) =
    let kind = gtMsgKind m
    let f = gtMsgFields m
    let mutable h = structAt<GtHdr> f
    let ring = int h.ReplyRing
    let tag = h.Tag
    gtsSet GT_E_ARG 0 0 0
    if kind = GT_BO_ALLOC then gtsAlloc f
    elif kind = GT_BO_GGTT then gtsGgtt f
    elif kind = GT_BO_FREE then gtsFree f
    elif kind = GT_KERNEL_LOAD then gtsKLoad f
    elif kind = GT_BATCH then gtsBatch f (gtsMsgLen m)
    elif kind = GT_OPEN_T then
        let cid = gtCliOpen ()
        if cid > 0 then gtsSet 0 0 cid 0 else gtsSet GT_E_SPACE 0 0 0
    gtsReply ring tag
