[<AutoOpen>]
module GtClient

// ============================================================================
// GT client helpers (track J3): thin wrappers over the gtProc request ring
// (gt_proc.fs).  `rr` is the calling proc's reply ring (gtcRingNew).
// ============================================================================
let gttOpen (rr: int) = gtcCall rr GT_OPEN (Array.zeroCreate<int> 0) 0

let gttBoNew (rr: int) (cid: int) (bytes: int) =
    let gttArgs = Array.zeroCreate<int> 14
    gttArgs.[0] <- cid
    gttArgs.[1] <- bytes
    gttArgs.[2] <- BO_SYS ||| BO_CPU_ACCESS
    gtcCall rr GT_BO_NEW gttArgs 3

let gttMap (rr: int) (cid: int) (bo: int) =
    let gttArgs = Array.zeroCreate<int> 14
    gttArgs.[0] <- cid
    gttArgs.[1] <- bo
    let gttHi = Array.zeroCreate<int> 1
    let lo = gtcCall2 rr GT_BO_MAP gttArgs 2 gttHi
    gpuVaOf ((int64 lo &&& 4294967295L) ||| ((int64 gttHi.[0] &&& 4294967295L) <<< 32))

let gttWait (rr: int) (f: int) =
    let gttArgs = Array.zeroCreate<int> 14
    gttArgs.[0] <- f
    gtcCall rr GT_WAIT gttArgs 1

let gttFill (rr: int) (bo: int) (pitch: int) (x: int) (y: int) (w: int) (h: int) (argb: int) =
    let gttArgs = Array.zeroCreate<int> 14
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
    let gttArgs = Array.zeroCreate<int> 14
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

let gttExec (rr: int) (cid: int) (eng: int) (batchBo: int) (va: GpuVa) (bo1: int) (bo2: int) =
    let gttArgs = Array.zeroCreate<int> 14
    gttArgs.[0] <- cid
    gttArgs.[1] <- eng
    gttArgs.[2] <- batchBo
    gttArgs.[3] <- int (int64 va &&& 4294967295L)
    gttArgs.[4] <- int (int64 va >>> 32)
    let n = (if bo1 <> 0 then 1 else 0) + (if bo2 <> 0 then 1 else 0)
    gttArgs.[5] <- n
    gttArgs.[6] <- if bo1 <> 0 then bo1 else bo2
    gttArgs.[7] <- bo2
    gtcCall rr GT_EXEC gttArgs 8

let gttClose (rr: int) (cid: int) =
    let gttArgs = Array.zeroCreate<int> 14
    gttArgs.[0] <- cid
    gtcCall rr GT_CLOSE gttArgs 1

