[<AutoOpen>]
module GtClient

// ============================================================================
// GT client helpers (track J3): thin wrappers over the gtProc request ring
// (gt_proc.fs).  `rr` is the calling proc's reply ring (gtcRingNew).
// ============================================================================
let gttArgs : int[] = Array.zeroCreate 14
let gttHi : int[] = Array.zeroCreate 1

let gttA0 () =
    let mutable i = 0
    while i < 14 do
        gttArgs.[i] <- 0
        i <- i + 1

let gttOpen (rr: int) = gtcCall rr GT_OPEN gttArgs 0

let gttBoNew (rr: int) (cid: int) (bytes: int) =
    gttA0 ()
    gttArgs.[0] <- cid
    gttArgs.[1] <- bytes
    gttArgs.[2] <- BO_SYS ||| BO_CPU_ACCESS
    gtcCall rr GT_BO_NEW gttArgs 3

let gttMap (rr: int) (cid: int) (bo: int) =
    gttA0 ()
    gttArgs.[0] <- cid
    gttArgs.[1] <- bo
    let lo = gtcCall2 rr GT_BO_MAP gttArgs 2 gttHi
    (lo &&& gpuM32) ||| (gttHi.[0] <<< 32)

let gttWait (rr: int) (f: int) =
    gttA0 ()
    gttArgs.[0] <- f
    gtcCall rr GT_WAIT gttArgs 1

let gttFill (rr: int) (bo: int) (pitch: int) (x: int) (y: int) (w: int) (h: int) (argb: int) =
    gttA0 ()
    gttArgs.[0] <- bo
    gttArgs.[1] <- 0
    gttArgs.[2] <- pitch
    gttArgs.[3] <- x
    gttArgs.[4] <- y
    gttArgs.[5] <- w
    gttArgs.[6] <- h
    gttArgs.[7] <- argb
    gtcCall rr GT_FILL gttArgs 8

let gttCopy (rr: int) (sbo: int) (spitch: int) (sx: int) (sy: int) (dbo: int) (dpitch: int) (dx: int) (dy: int) (w: int) (h: int) =
    gttA0 ()
    gttArgs.[0] <- sbo
    gttArgs.[1] <- 0
    gttArgs.[2] <- spitch
    gttArgs.[3] <- sx
    gttArgs.[4] <- sy
    gttArgs.[5] <- dbo
    gttArgs.[6] <- 0
    gttArgs.[7] <- dpitch
    gttArgs.[8] <- dx
    gttArgs.[9] <- dy
    gttArgs.[10] <- w
    gttArgs.[11] <- h
    gtcCall rr GT_COPY gttArgs 12

let gttExec (rr: int) (cid: int) (eng: int) (batchBo: int) (va: int) (bo1: int) (bo2: int) =
    gttA0 ()
    gttArgs.[0] <- cid
    gttArgs.[1] <- eng
    gttArgs.[2] <- batchBo
    gttArgs.[3] <- va &&& gpuM32
    gttArgs.[4] <- va >>> 32
    let n = (if bo1 <> 0 then 1 else 0) + (if bo2 <> 0 then 1 else 0)
    gttArgs.[5] <- n
    gttArgs.[6] <- if bo1 <> 0 then bo1 else bo2
    gttArgs.[7] <- bo2
    gtcCall rr GT_EXEC gttArgs 8

let gttClose (rr: int) (cid: int) =
    gttA0 ()
    gttArgs.[0] <- cid
    gtcCall rr GT_CLOSE gttArgs 1


// ============================================================================
// Typed compositor API (gt_comp.fs; GT_COMP_API.txt).  gtcRep after a call:
// [status; fence; val; val2].
// ============================================================================
let gtcRep : int[] = Array.zeroCreate 4

// New request message of `kind` with `fieldBytes` of fields; writes the
// common header fields and returns the message (0 = no memory).
let gtcTNew (kind: int) (fieldBytes: int) (cid: int) (rr: int) (tag: int) (inFence: int) =
    let m = msgAlloc (gtMsgHdrBytes + fieldBytes)
    if m > 0 then
        let f = gtMsgInit m kind (gtMsgHdrBytes + fieldBytes)
        memzero f fieldBytes
        let mutable h = structAt<GtHdr> f
        h.Cid <- cid
        h.Tag <- tag
        h.InFence <- inFence
        h.ReplyRing <- int64 rr
    m

// Send and wait for the reply; returns its status.
let gtcTCall (m: int) (rr: int) =
    if m <= 0 || gtReqRing = 0 then -3
    elif ringTryWriteWake gtReqRing m <> 1 then
        msgRelease m
        -3
    else
    let resp = sync (Recv rr) 0
    let mutable p = structAt<GtReply> (gtMsgFields resp)
    gtcRep.[0] <- gtSx32 p.Status
    gtcRep.[1] <- p.Fence
    gtcRep.[2] <- p.Val
    gtcRep.[3] <- int p.Val2
    msgRelease resp
    gtcRep.[0]

let gtcOpenT (rr: int) =
    let st = gtcTCall (gtcTNew GT_OPEN_T 24 0 rr 0 0) rr
    if st = 0 then gtcRep.[2] else -1

// SCANOUT|cache or plain BO of `bytes`; 0 on failure.
let gtcAlloc (rr: int) (cid: int) (bytes: int) (flags: int) =
    let m = gtcTNew GT_BO_ALLOC 40 cid rr 0 0
    if m > 0 then
        let mutable q = structAt<GtReqAlloc> (gtMsgFields m)
        q.Bytes <- bytes
        q.Flags <- flags
        q.Align <- 4096
    if gtcTCall m rr = 0 then gtcRep.[2] else 0

let gtcBoReq (rr: int) (cid: int) (kind: int) (bo: int) =
    let m = gtcTNew kind 32 cid rr 0 0
    if m > 0 then
        let mutable q = structAt<GtReqBo> (gtMsgFields m)
        q.Bo <- bo
    gtcTCall m rr

// GGTT offset of a scanout BO (-1 if none).
let gtcGgtt (rr: int) (cid: int) (bo: int) =
    if gtcBoReq rr cid GT_BO_GGTT bo = 0 then gtcRep.[3] else -1
let gtcFree (rr: int) (cid: int) (bo: int) =
    let m = gtcTNew GT_BO_FREE 32 cid rr 0 0
    if m > 0 then
        let mutable q = structAt<GtReqBoFree> (gtMsgFields m)
        q.FrBo <- bo
    gtcTCall m rr

// Load a GKP package held in buf `h` (the handle passes to the GT proc).
let gtcKLoad (rr: int) (cid: int) (h: int) (bytes: int) =
    let m = gtcTNew GT_KERNEL_LOAD 40 cid rr 0 0
    if m > 0 then
        let mutable q = structAt<GtReqKLoad> (gtMsgFields m)
        q.PkgBuf <- int64 h
        q.PkgBytes <- bytes
    if gtcTCall m rr = 0 then gtcRep.[2] else 0

// Package from an int64[] (gkp_*.fs) into a fresh buf, then load it.
let gtcKLoadPkg (rr: int) (cid: int) (p: int64[]) =
    let bytes = Array.length p * 4
    let h = bufAlloc bytes
    if h = 0 then 0
    else
    let a = bufAddr h
    let mutable i = 0
    while i < Array.length p do
        ptrWrite32 (a + i * 4) (int p.[i])
        i <- i + 1
    gtcKLoad rr cid h bytes

// ---- batches: gtbNew, then gtbFill / gtbCopy / gtbKernel*, then gtbSubmit ----
let gtbNew (cid: int) (rr: int) (inFence: int) =
    let m = gtcTNew GT_BATCH (gtReqBatchBytes + GT_BATCH_MAX * GT_SLOT_BYTES) cid rr 0 inFence
    m

let gtbSlot (m: int) (i: int) = gtMsgFields m + gtReqBatchBytes + i * GT_SLOT_BYTES

let gtbSurf (sa: int) (bo: int) (off: int) (pitch: int) (fmt: int) (w: int) (h: int) (tiling: int) =
    let mutable s = structAt<GtSurf> sa
    s.SBo <- bo
    s.SOff <- off
    s.SPitch <- pitch
    s.SFmt <- fmt
    s.SW <- w
    s.SH <- h
    s.STiling <- tiling

let gtbRect (ra: int) (x: int) (y: int) (w: int) (h: int) =
    let mutable r = structAt<GtRect> ra
    r.RX <- x
    r.RY <- y
    r.RRW <- w
    r.RRH <- h

// Fill op i: surface (bo, pitch, w x h, linear/X), rect, color.
let gtbFill (m: int) (i: int) (bo: int) (pitch: int) (w: int) (h: int) (tiling: int) (x: int) (y: int) (rw: int) (rh: int) (color: int) =
    let a = gtbSlot m i
    ptrWrite32 a GT_OP_FILL
    ptrWrite32 (a + 4) color
    gtbSurf (a + gtOpFillSurf) bo 0 pitch GT_FMT_ARGB w h tiling
    gtbRect (a + gtOpFillRect) x y rw rh

// Copy op i: src (bo, pitch, w x h) at (sx,sy) -> dst (bo, pitch, w x h, tiling) at (dx,dy).
let gtbCopy (m: int) (i: int) (sbo: int) (spitch: int) (sw: int) (sh: int)
            (dbo: int) (dpitch: int) (dw: int) (dh: int) (dtiling: int)
            (sx: int) (sy: int) (dx: int) (dy: int) (rw: int) (rh: int) =
    let a = gtbSlot m i
    ptrWrite32 a GT_OP_COPY
    gtbSurf (a + gtOpCopySrc) sbo 0 spitch GT_FMT_ARGB sw sh 0
    gtbSurf (a + gtOpCopyDst) dbo 0 dpitch GT_FMT_ARGB dw dh dtiling
    let mutable r = structAt<GtOpCopyRect> (a + gtOpCopyRect)
    r.CSX <- sx
    r.CSY <- sy
    r.CDX <- dx
    r.CDY <- dy
    r.CRW <- rw
    r.CRH <- rh

// Kernel op i: kid, dest rect; then gtbKSurf for S0..S(n-1) and gtbKParam.
let gtbKernel (m: int) (i: int) (kid: int) (nsurf: int) (x: int) (y: int) (rw: int) (rh: int) =
    let a = gtbSlot m i
    let mutable k = structAt<GtOpKernelHdr> a
    k.XKind <- GT_OP_KERNEL
    k.XKid <- kid
    k.XNSurf <- nsurf
    gtbRect (a + gtOpKRect) x y rw rh
let gtbKSurf (m: int) (i: int) (si: int) (bo: int) (off: int) (pitch: int) (fmt: int) (w: int) (h: int) (tiling: int) =
    gtbSurf (gtbSlot m i + gtOpKSurf + 28 * si) bo off pitch fmt w h tiling
let gtbKParam (m: int) (i: int) (pi: int) (v: int) =
    ptrWrite32 (gtbSlot m i + gtOpKParams + 4 * pi) v

// Submit n ops; returns the batch fence (>= 0) or an error (< 0).
let gtbSubmit (m: int) (n: int) (rr: int) =
    if m <= 0 then -3
    else
    let mutable q = structAt<GtReqBatch> (gtMsgFields m)
    q.N <- n
    let _ = gtMsgInit m GT_BATCH (gtMsgHdrBytes + gtReqBatchBytes + n * GT_SLOT_BYTES)
    let st = gtcTCall m rr
    if st = 0 then gtcRep.[1] else st
