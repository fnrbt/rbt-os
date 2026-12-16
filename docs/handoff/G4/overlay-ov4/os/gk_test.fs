[<AutoOpen>]
module GkTest

// ============================================================================
// OS self-test of the compositor GPU kernels (track G4): os/gkp_comp.fs run
// on the GT through J3's GT owner proc (GT_KERNEL_LOAD + GT_BATCH kernel ops,
// by message only), checked against the CPU reference os/gk_ref.fs over the
// whole destination BO (pixels outside the rect must stay untouched).
// Bit-exact for every kernel; the gate allows +-1 per channel for scale.
// Runs only with -fw_cfg name=opt/fsc/gktest,string=1; prints "[GK-T] ...".
// ============================================================================

let gktSeed : int[] = Array.zeroCreate 1
let gktPass : int[] = Array.zeroCreate 1
let gktFail : int[] = Array.zeroCreate 1
let gktMaxDiff : int[] = Array.zeroCreate 1

// 31-bit LCG (fsc ints are 64-bit but literals must fit F#'s int32)
let gktRand () =
    let s = (gktSeed.[0] * 1103515245 + 12345) &&& 2147483647
    gktSeed.[0] <- s
    s >>> 4

// random 32-bit word
let gktWord () = (((gktRand () &&& 65535) <<< 16) ||| (gktRand () &&& 65535))

let gktRange (n: int) = if n <= 1 then 0 else (gktRand ()) % n

let gktBoBytes = 65536

// Surfaces S0..S3 (BOs); addresses: 0 = S0, 1 = S1, 2 = reference copy of
// S0, 3 = S2, 4 = reference copy of S1 (CPU only), 5 = S3
let gktBo : int[] = Array.zeroCreate 4
let gktAddr : int[] = Array.zeroCreate 6
let gktPitch : int[] = Array.zeroCreate 4
let gktFmtA : int[] = Array.zeroCreate 4
let gktTil : int[] = Array.zeroCreate 4
let gktW : int[] = Array.zeroCreate 4
let gktH : int[] = Array.zeroCreate 4
let gktP : int[] = Array.zeroCreate 32
let gktBases : int[] = Array.zeroCreate 4
let gktKid : int[] = Array.zeroCreate 16

let gktFillRandom (a: int) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        ptrWrite32 (a + i) (gktWord ())
        i <- i + 4

let gktBpp (fmt: int) = if fmt = 3 then 2 elif fmt = 4 then 1 else 4

// Pick a surface layout: fmt, tiling, W, H, pitch (fits gktBoBytes).
let gktLayout (s: int) (fmt: int) =
    let til = gktRange 2
    let bpp = gktBpp fmt
    gktFmtA.[s] <- fmt
    gktTil.[s] <- til
    if til = 1 then
        gktW.[s] <- 8 + gktRange (512 / bpp - 8)
        gktH.[s] <- 8 + gktRange 100
        gktPitch.[s] <- 512
    else
        gktW.[s] <- 8 + gktRange 100
        gktH.[s] <- 8 + gktRange 60
        gktPitch.[s] <- gktW.[s] * bpp + 4 * gktRange 4

let gktSetSurfParams (s: int) =
    gktP.[4 + s] <- gktPitch.[s]
    gktP.[8 + s] <- gktFmtA.[s] ||| (gktTil.[s] <<< 8)
    gktP.[12 + s] <- gktW.[s] ||| (gktH.[s] <<< 16)

let gktClearParams () =
    let mutable i = 0
    while i < 32 do
        gktP.[i] <- 0
        i <- i + 1

// Dest rect inside S0; source origin so the rect stays inside S1.
let gktRect () =
    let rw = 1 + gktRange gktW.[0]
    let rh = 1 + gktRange gktH.[0]
    gktP.[0] <- gktRange (gktW.[0] - rw + 1)
    gktP.[1] <- gktRange (gktH.[0] - rh + 1)
    gktP.[2] <- rw
    gktP.[3] <- rh

let gktSrcOrigin () =
    // shrink the rect to the source when needed
    if gktP.[2] > gktW.[1] then gktP.[2] <- gktW.[1]
    if gktP.[3] > gktH.[1] then gktP.[3] <- gktH.[1]
    gktP.[16] <- gktRange (gktW.[1] - gktP.[2] + 1)
    gktP.[17] <- gktRange (gktH.[1] - gktP.[3] + 1)

let gktPremulColour () =
    let a = gktRange 256
    (a <<< 24) ||| (gktRange (a + 1) <<< 16) ||| (gktRange (a + 1) <<< 8) ||| gktRange (a + 1)

let gktAlpha () =
    let k = gktRange 3
    if k = 0 then 255 elif k = 1 then 0 else gktRange 256

let gktScaleParams () =
    let sw = gktW.[1]
    let sh = gktH.[1]
    let x0 = gktRange sw
    let y0 = gktRange sh
    gktP.[16] <- gktRange ((sw + 3) * 65536) - 3 * 65536
    gktP.[17] <- gktRange ((sh + 3) * 65536) - 3 * 65536
    gktP.[18] <- 1 + gktRange (4 * 65536)
    gktP.[19] <- 1 + gktRange (4 * 65536)
    gktP.[20] <- x0
    gktP.[21] <- y0
    gktP.[22] <- x0 + gktRange (sw - x0)
    gktP.[23] <- y0 + gktRange (sh - y0)

// Kernel-specific parameters (after the layouts and the dest rect).
let gktExtra (id: int) =
    if id = 3 then gktAlpha ()
    elif id = 5 then gktWord ()
    elif id = 6 then gktPremulColour ()
    else 0

let gktSrcParams (id: int) =
    gktSrcOrigin ()
    gktP.[18] <- gktExtra id

let gktFillParams () =
    gktP.[16] <- gktWord ()

let gktSolidParams () =
    gktP.[16] <- gktPremulColour ()
    gktP.[17] <- gktAlpha ()

let gktKernelParams (id: int) =
    if id = 1 then gktFillParams ()
    elif id = 4 then gktScaleParams ()
    elif id = 7 then gktSolidParams ()
    else gktSrcParams id

let gktSrcFmt (id: int) =
    if id = 5 then 1 + gktRange 4
    elif id = 6 then 4
    else 1 + gktRange 2

let gktNSurf (id: int) =
    if id = 1 || id = 7 || id = 10 then 1
    elif id = 8 || id = 11 || id = 12 then 3
    elif id = 9 then 4
    else 2

// Compare a BO with its reference; returns mismatching bytes beyond tol.
let gktCompareAt (got: int) (exp: int) (tol: int) =
    let mutable bad = 0
    let mutable i = 0
    while i < gktBoBytes do
        let g = ptrRead8 (got + i) &&& 255
        let e = ptrRead8 (exp + i) &&& 255
        let d = if g > e then g - e else e - g
        if d > gktMaxDiff.[0] then gktMaxDiff.[0] <- d
        if d > tol then
            if bad = 0 then
                putS "[GK-T]   first mismatch at byte "
                putd i
                putS " exp "
                putx e
                putS " got "
                putx g
                nl ()
            bad <- bad + 1
        i <- i + 1
    bad

let gktCompare (tol: int) = gktCompareAt gktAddr.[0] gktAddr.[2] tol

let gktCopyBytes (dst: int) (src: int) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8

let gktPrintCase (id: int) (k: int) (bad: int) =
    putS (if bad = 0 then "[GK-T] PASS " else "[GK-T] FAIL ")
    putS "kernel "
    putd id
    putS " case "
    putd k
    putS " dst fmt "
    putd gktFmtA.[0]
    putS " til "
    putd gktTil.[0]
    putS " src fmt "
    putd gktFmtA.[1]
    putS " til "
    putd gktTil.[1]
    putS " rect "
    putd gktP.[0]
    putS ","
    putd gktP.[1]
    putS " "
    putd gktP.[2]
    putS "x"
    putd gktP.[3]
    if bad <> 0 then
        putS " mismatches "
        putd bad
    nl ()

// Submit kernel id over the current params as a 1-op batch; returns the
// wait status (1 ok) or a negative submit error.
let gktSubmit (rr: int) (cid: int) (id: int) =
    let m = gtbNew cid rr 0
    gtbKernel m 0 gktKid.[id] (gktNSurf id) gktP.[0] gktP.[1] gktP.[2] gktP.[3]
    gtbKSurf m 0 0 gktBo.[0] 0 gktPitch.[0] gktFmtA.[0] gktW.[0] gktH.[0] gktTil.[0]
    if gktNSurf id >= 2 then
        gtbKSurf m 0 1 gktBo.[1] 0 gktPitch.[1] gktFmtA.[1] gktW.[1] gktH.[1] gktTil.[1]
    if gktNSurf id >= 3 then
        gtbKSurf m 0 2 gktBo.[2] 0 gktPitch.[2] gktFmtA.[2] gktW.[2] gktH.[2] gktTil.[2]
    if gktNSurf id = 4 then
        gtbKSurf m 0 3 gktBo.[3] 0 gktPitch.[3] gktFmtA.[3] gktW.[3] gktH.[3] gktTil.[3]
    let mutable i = 0
    while i < 8 do
        gtbKParam m 0 i gktP.[16 + i]
        i <- i + 1
    let f = gtbSubmit m 1 rr
    if f < 0 then f else gttWait rr f

let gktCase (rr: int) (cid: int) (id: int) (k: int) =
    gktClearParams ()
    gktLayout 0 (1 + gktRange 2)
    gktLayout 1 (gktSrcFmt id)
    gktSetSurfParams 0
    gktSetSurfParams 1
    gktRect ()
    gktKernelParams id
    gktFillRandom gktAddr.[0] gktBoBytes
    gktFillRandom gktAddr.[1] gktBoBytes
    gktCopyBytes gktAddr.[2] gktAddr.[0] gktBoBytes
    gktBases.[0] <- gktAddr.[2]
    gktBases.[1] <- gktAddr.[1]
    gkrRun id gktBases gktP
    let st = gktSubmit rr cid id
    let bad = if st = 1 then gktCompare (if id = GKC_SCALE then 1 else 0) else 0 - 1
    gktPrintCase id k bad
    if bad = 0 then gktPass.[0] <- gktPass.[0] + 1 else gktFail.[0] <- gktFail.[0] + 1

// ---- 8 bgra_nv12: S0 = Y (R8), S1 = UV (R8, H/2 rows), S2 = BGRA source ----
let gktLayoutFixed (s: int) (fmt: int) (w: int) (h: int) =
    let til = gktRange 2
    gktFmtA.[s] <- fmt
    gktTil.[s] <- til
    gktW.[s] <- w
    gktH.[s] <- h
    gktPitch.[s] <- if til = 1 then 512 else w * gktBpp fmt + 4 * gktRange 4

let gktNv12Layout () =
    let w = 4 * (2 + gktRange 30)
    let h = 2 * (1 + gktRange 20)
    gktLayoutFixed 0 4 w h
    gktLayoutFixed 1 4 w (h / 2)
    let rw = 4 * (1 + gktRange (w / 4))
    let rh = 2 * (1 + gktRange (h / 2))
    gktP.[0] <- 4 * gktRange ((w - rw) / 4 + 1)
    gktP.[1] <- 2 * gktRange ((h - rh) / 2 + 1)
    gktP.[2] <- rw
    gktP.[3] <- rh
    gktLayoutFixed 2 (1 + gktRange 2) (rw + gktRange 4) (rh + gktRange 10)
    gktP.[16] <- gktRange (gktW.[2] - rw + 1)
    gktP.[17] <- gktRange (gktH.[2] - rh + 1)
    gktSetSurfParams 0
    gktSetSurfParams 1
    gktSetSurfParams 2

let gktCaseNv12 (rr: int) (cid: int) (k: int) =
    gktClearParams ()
    gktNv12Layout ()
    gktFillRandom gktAddr.[0] gktBoBytes
    gktFillRandom gktAddr.[1] gktBoBytes
    gktFillRandom gktAddr.[3] gktBoBytes
    gktCopyBytes gktAddr.[2] gktAddr.[0] gktBoBytes
    gktCopyBytes gktAddr.[4] gktAddr.[1] gktBoBytes
    gktBases.[0] <- gktAddr.[2]
    gktBases.[1] <- gktAddr.[4]
    gktBases.[2] <- gktAddr.[3]
    gkrRunNv12 gktBases gktP
    let st = gktSubmit rr cid 8
    let bad = if st = 1 then gktCompareAt gktAddr.[0] gktAddr.[2] 0 + gktCompareAt gktAddr.[1] gktAddr.[4] 0 else 0 - 1
    gktPrintCase 8 k bad
    if bad = 0 then gktPass.[0] <- gktPass.[0] + 1 else gktFail.[0] <- gktFail.[0] + 1

// ---- 9 nv12_half: S0/S1 = dest Y/UV, S2/S3 = source Y/UV (all R8) ----
let gktHalfLayout () =
    let w = 4 * (2 + gktRange 30)
    let h = 2 * (1 + gktRange 20)
    gktLayoutFixed 0 4 w h
    gktLayoutFixed 1 4 w (h / 2)
    let rw = 4 * (1 + gktRange (w / 4))
    let rh = 2 * (1 + gktRange (h / 2))
    gktP.[0] <- 4 * gktRange ((w - rw) / 4 + 1)
    gktP.[1] <- 2 * gktRange ((h - rh) / 2 + 1)
    gktP.[2] <- rw
    gktP.[3] <- rh
    let sw = 2 * rw + 4 * gktRange 8
    let sh = 2 * rh + 2 * gktRange 8
    gktLayoutFixed 2 4 sw sh
    gktLayoutFixed 3 4 sw (sh / 2)
    gktP.[16] <- 4 * gktRange ((sw - 2 * rw) / 4 + 1)
    gktP.[17] <- 2 * gktRange ((sh - 2 * rh) / 2 + 1)
    gktSetSurfParams 0
    gktSetSurfParams 1
    gktSetSurfParams 2
    gktSetSurfParams 3

let gktCaseHalf (rr: int) (cid: int) (k: int) =
    gktClearParams ()
    gktHalfLayout ()
    gktFillRandom gktAddr.[0] gktBoBytes
    gktFillRandom gktAddr.[1] gktBoBytes
    gktFillRandom gktAddr.[3] gktBoBytes
    gktFillRandom gktAddr.[5] gktBoBytes
    gktCopyBytes gktAddr.[2] gktAddr.[0] gktBoBytes
    gktCopyBytes gktAddr.[4] gktAddr.[1] gktBoBytes
    gktBases.[0] <- gktAddr.[2]
    gktBases.[1] <- gktAddr.[4]
    gktBases.[2] <- gktAddr.[3]
    gktBases.[3] <- gktAddr.[5]
    gkrRunNv12Half gktBases gktP
    let st = gktSubmit rr cid 9
    let bad = if st = 1 then gktCompareAt gktAddr.[0] gktAddr.[2] 0 + gktCompareAt gktAddr.[1] gktAddr.[4] 0 else 0 - 1
    gktPrintCase 9 k bad
    if bad = 0 then gktPass.[0] <- gktPass.[0] + 1 else gktFail.[0] <- gktFail.[0] + 1

// ---- 10 rrect_mask / 11 blur_h_r8 / 12 blur_v_r8: S0 = R8 mask ----
// dest R8 surface w = 4k, rect X, RW multiples of 4
let gktMaskDest (hmax: int) =
    let w = 4 * (2 + gktRange 30)
    let h = 1 + gktRange hmax
    gktLayoutFixed 0 4 w h
    let rw = 4 * (1 + gktRange (w / 4))
    let rh = 1 + gktRange h
    gktP.[0] <- 4 * gktRange ((w - rw) / 4 + 1)
    gktP.[1] <- gktRange (h - rh + 1)
    gktP.[2] <- rw
    gktP.[3] <- rh
    gktSetSurfParams 0

let gktRadius () =
    let k = gktRange 3
    if k = 0 then 0 elif k = 1 then gktRange 40 else 8

let gktRrectParams () =
    let w = gktW.[0]
    let h = gktH.[0]
    gktP.[16] <- gktRange (w + 8) - 8
    gktP.[17] <- gktRange (h + 8) - 8
    gktP.[18] <- gktRange (w + 8)
    gktP.[19] <- gktRange (h + 8)
    gktP.[20] <- gktRadius ()

// blur source S1 (R8, any width, pitch a multiple of 4) and table S2
let gktBlurSrc () =
    let rw = gktP.[2]
    let rh = gktP.[3]
    let sw = rw + (if gktRange 2 = 0 then 4 * gktRange 20 else gktRange 20)
    let sh = rh + gktRange 40
    gktLayoutFixed 1 4 sw sh
    if gktTil.[1] = 0 then gktPitch.[1] <- ((sw + 3) &&& (0 - 4)) + 4 * gktRange 4
    gktP.[16] <- 4 * gktRange ((sw - rw) / 4 + 1)
    gktP.[17] <- gktRange (sh - rh + 1)
    gktFmtA.[2] <- 4
    gktTil.[2] <- 0
    gktW.[2] <- 208
    gktH.[2] <- 1
    gktPitch.[2] <- 208
    gktSetSurfParams 1
    gktSetSurfParams 2

let gktBlurRadius () =
    let k = gktRange 4
    if k = 0 then 0 elif k = 1 then 24 else 1 + gktRange 24

let gktCaseMask (rr: int) (cid: int) (id: int) (k: int) =
    gktClearParams ()
    gktMaskDest (if id = 10 then 60 else 40)
    gktFillRandom gktAddr.[0] gktBoBytes
    gktFillRandom gktAddr.[1] gktBoBytes
    if id = 10 then gktRrectParams ()
    else gktBlurSrc ()
    if id <> 10 then
        gktP.[18] <- gkrBlurTable (gktBlurRadius ()) gktAddr.[3]
        gktP.[19] <- gkrBlurShift
        gktP.[20] <- gkrBlurRound
    gktCopyBytes gktAddr.[2] gktAddr.[0] gktBoBytes
    gktBases.[0] <- gktAddr.[2]
    gktBases.[1] <- gktAddr.[1]
    gktBases.[2] <- gktAddr.[3]
    if id = 10 then gkrRunRrect gktBases gktP
    else gkrRunBlur (if id = 12 then 1 else 0) gktBases gktP
    let st = gktSubmit rr cid id
    let bad = if st = 1 then gktCompare 0 else 0 - 1
    gktPrintCase id k bad
    if bad = 0 then gktPass.[0] <- gktPass.[0] + 1 else gktFail.[0] <- gktFail.[0] + 1

let gktAnyCase (rr: int) (cid: int) (id: int) (k: int) =
    if id = GKC_BGRA_NV12 then gktCaseNv12 rr cid k
    elif id = GKC_NV12_HALF then gktCaseHalf rr cid k
    elif id >= GKC_RRECT_MASK then gktCaseMask rr cid id k
    else gktCase rr cid id k

let gktLoadAll (rr: int) (cid: int) =
    let mutable ok = 1
    let mutable id = 1
    while id <= GKC_COUNT do
        let kid = gtcKLoadPkg rr cid (gkpCompById id)
        gktKid.[id] <- kid
        if kid <= 0 then ok <- 0
        id <- id + 1
    ok

let gktCasesPerKernel = 12

let gktRunAll (rr: int) (cid: int) =
    let mutable id = 1
    while id <= GKC_COUNT do
        gktMaxDiff.[0] <- 0
        let mutable k = 0
        while k < gktCasesPerKernel do
            gktAnyCase rr cid id k
            k <- k + 1
        putS "[GK-T] kernel "
        putd id
        putS " max |diff| "
        putd gktMaxDiff.[0]
        nl ()
        id <- id + 1

let gktRef1 : int[] = Array.zeroCreate 1

let gktWithBos (rr: int) (cid: int) (refBuf: int) =
    gktAddr.[0] <- boCpuAddrAt gktBo.[0] 0
    gktAddr.[1] <- boCpuAddrAt gktBo.[1] 0
    gktAddr.[2] <- bufAddr refBuf
    gktAddr.[3] <- boCpuAddrAt gktBo.[2] 0
    gktAddr.[4] <- bufAddr gktRef1.[0]
    gktAddr.[5] <- boCpuAddrAt gktBo.[3] 0
    if gktLoadAll rr cid = 0 then
        putS "[GK-T] FAIL kernel load\n"
        gktFail.[0] <- gktFail.[0] + 1
    else gktRunAll rr cid
    let _ = gtcFree rr cid gktBo.[0]
    let _ = gtcFree rr cid gktBo.[1]
    let _ = gtcFree rr cid gktBo.[2]
    let _ = gtcFree rr cid gktBo.[3]
    bufRelease refBuf
    bufRelease gktRef1.[0]

let gktSetupFail (cid: int) =
    putS "[GK-T] FAIL setup cid="
    putd cid
    nl ()
    gktFail.[0] <- gktFail.[0] + 1

let gktMain () =
    putS "[GK-T] start\n"
    gktSeed.[0] <- 20261215
    let rr = gtcRingNew ()
    let cid = gtcOpenT rr
    gktBo.[0] <- if cid > 0 then gtcAlloc rr cid gktBoBytes 0 else 0
    gktBo.[1] <- if cid > 0 then gtcAlloc rr cid gktBoBytes 0 else 0
    gktBo.[2] <- if cid > 0 then gtcAlloc rr cid gktBoBytes 0 else 0
    gktBo.[3] <- if cid > 0 then gtcAlloc rr cid gktBoBytes 0 else 0
    let refBuf = bufAlloc gktBoBytes
    gktRef1.[0] <- bufAlloc gktBoBytes
    if cid <= 0 || gktBo.[0] = 0 || gktBo.[1] = 0 || gktBo.[2] = 0 || gktBo.[3] = 0 || refBuf = 0 || gktRef1.[0] = 0 then gktSetupFail cid
    else gktWithBos rr cid refBuf
    putS "[GK-T] done pass="
    putd gktPass.[0]
    putS " fail="
    putd gktFail.[0]
    nl ()

// Kernel hook (after gtBoot): spawn the self-test when asked for.
let gkTestBoot () =
    if intelBar0 <> 0 && fwcfgFind "opt/fsc/gktest" <> 0 then
        let p = spawnWith 0 0 0 (fun () -> gktMain ())
        putS "[GK-T] test pid="
        putd p
        nl ()
