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

