[<AutoOpen>]
module GtTest

// ============================================================================
// GT self-test clients (track J3).  Run with QEMU
//   -fw_cfg name=opt/fsc/gttest,string=1
// Each check prints "[GT-T] <name> PASS|FAIL ..."; the run ends with
// "[GT-T] done pass=N fail=M".  Results are verified on the CPU against a
// reference computed in the OS.
// ============================================================================
let mutable gttPass = 0
let mutable gttFail = 0

let gttResult (name: string) (ok: int) (detail: int) =
    putS "[GT-T] "
    putS name
    if ok = 1 then
        putS " PASS"
        gttPass <- gttPass + 1
    else
        putS " FAIL detail="
        putd detail
        gttFail <- gttFail + 1
    nl ()

// ---- CPU reference checks ----
// Count of pixels in [x,y,w,h] of a pitch-linear 32 bpp surface != argb.
let gttCountNot (bas: int) (pitch: int) (x: int) (y: int) (w: int) (h: int) (argb: int) =
    let mutable bad = 0
    let mutable r = 0
    while r < h do
        let row = bas + (y + r) * pitch + x * 4
        let mutable i = 0
        while i < w do
            if ptrRead32 (row + i * 4) <> argb then bad <- bad + 1
            i <- i + 1
        r <- r + 1
    bad

let gttPattern (bas: int) (bytes: int) (seed: int) =
    let mutable i = 0
    while i < bytes / 4 do
        ptrWrite32 (bas + i * 4) ((i * ((0x9E37 <<< 16) ||| 0x79B1) + seed) &&& gpuM32)
        i <- i + 1

// dst rect == src rect (both pitch-linear 32 bpp)
let gttCountDiff (s: int) (spitch: int) (sx: int) (sy: int) (d: int) (dpitch: int) (dx: int) (dy: int) (w: int) (h: int) =
    let mutable bad = 0
    let mutable r = 0
    while r < h do
        let mutable i = 0
        while i < w do
            if ptrRead32 (s + (sy + r) * spitch + (sx + i) * 4) <> ptrRead32 (d + (dy + r) * dpitch + (dx + i) * 4) then bad <- bad + 1
            i <- i + 1
        r <- r + 1
    bad

// ---- batches (written by the client on the CPU, executed from its PPGTT) ----
let gttEmitP = Array.zeroCreate<int> 1
let gttB (bas: int) (v: int) =
    ptrWrite32 (bas + gttEmitP.[0]) v
    gttEmitP.[0] <- gttEmitP.[0] + 4

// n stores of value (seed + i) to dstVa + 4 i, then BB_END.
let gttStoreBatch (b: int) (dstVa: int) (n: int) (seed: int) =
    gttEmitP.[0] <- 0
    let mutable i = 0
    while i < n do
        gttB b MI_STORE_DWORD_IMM
        gttB b ((dstVa + 4 * i) &&& gpuM32)
        gttB b ((dstVa + 4 * i) >>> 32)
        gttB b (seed + i)
        i <- i + 1
    gttB b MI_BB_END
    gttB b 0

let gttCheckStores (d: int) (n: int) (seed: int) =
    let mutable bad = 0
    let mutable i = 0
    while i < n do
        if ptrRead32 (d + 4 * i) <> seed + i then bad <- bad + 1
        i <- i + 1
    bad

// Poll-mode MI_SEMAPHORE_WAIT for *va == 1 (never true): a hang.
// A batch that jumps to itself with no MI_ARB_CHECK: no arbitration point,
// so it cannot be preempted (i915's selftest preempt-timeout spinner).  The
// GuC's preemption timeout, or our hangcheck under execlists, resets the engine.
let gttHangBatch (b: int) (va: int) =
    gttEmitP.[0] <- 0
    gttB b MI_BB_START_PPGTT
    gttB b (va &&& gpuM32)
    gttB b (va >>> 32)
    gttB b MI_BB_END

// ---- the tests ----
let gttBlits (rr: int) (cid: int) =
    let w = 256
    let h = 64
    let pitch = w * 4
    let a = gttBoNew rr cid (pitch * h)
    let b = gttBoNew rr cid (pitch * h)
    if a <= 0 || b <= 0 then gttResult "bo-create" 0 a
    else
    gttResult "bo-create" 1 0
    let pa = boCpuMap a
    let pb = boCpuMap b
    // fill: whole surface, then an inner rectangle
    let f1 = gttFill rr a pitch 0 0 w h 0x11223344
    let f2 = gttFill rr a pitch 17 5 100 33 (0x00ABCDEF ||| (0x7F <<< 24))
    let r2 = gttWait rr f2
    let r1 = gttWait rr f1
    let bad1 = gttCountNot pa pitch 17 5 100 33 (0x00ABCDEF ||| (0x7F <<< 24))
    let bad0 = gttCountNot pa pitch 0 40 w 24 0x11223344
    gttResult "blit-fill (XY_FAST_COLOR_BLT)" (if f1 > 0 && f2 > 0 && r1 = 1 && r2 = 1 && bad0 = 0 && bad1 = 0 then 1 else 0) (bad0 + bad1 + 1000 * (if r2 = 1 then 0 else 1))
    // copy: CPU pattern in b, copy a sub-rectangle into a at an offset
    gttPattern pb (pitch * h) 12345
    let f3 = gttCopy rr b pitch 3 7 a pitch 50 20 120 40
    let r3 = gttWait rr f3
    let bad3 = gttCountDiff pb pitch 3 7 pa pitch 50 20 120 40
    let bad4 = gttCountNot pa pitch 0 0 w 5 0x11223344
    gttResult "blit-copy (XY_FAST_COPY_BLT)" (if f3 > 0 && r3 = 1 && bad3 = 0 && bad4 = 0 then 1 else 0) (bad3 + bad4)
    // fence ordering: 8 queued fills, waiting on the last one implies all
    let mutable last = 0
    let mutable k = 0
    while k < 8 do
        last <- gttFill rr a pitch (k * 8) 0 8 4 (0x01000000 * (k + 1))
        k <- k + 1
    let r5 = gttWait rr last
    let mutable bad5 = 0
    k <- 0
    while k < 8 do
        bad5 <- bad5 + gttCountNot pa pitch (k * 8) 0 8 4 (0x01000000 * (k + 1))
        k <- k + 1
    gttResult "fence-order (8 queued jobs)" (if r5 = 1 && bad5 = 0 && gpuFenceDone last = 1 then 1 else 0) bad5
    boCpuUnmap a
    boCpuUnmap b
    boRelease a
    boRelease b

let gttBatches (rr: int) (cid: int) =
    let batch = gttBoNew rr cid 8192
    let dst = gttBoNew rr cid 4096
    let bva = gttMap rr cid batch
    let dva = gttMap rr cid dst
    if bva = 0 || dva = 0 then gttResult "ppgtt-map" 0 0
    else
    gttResult "ppgtt-map" 1 0
    let pbatch = boCpuMap batch
    let pdst = boCpuMap dst
    gttStoreBatch pbatch dva 64 1000
    let f = gttExec rr cid GT_BCS batch bva dst 0
    let r = gttWait rr f
    let bad = gttCheckStores pdst 64 1000
    gttResult "bcs batch (PPGTT stores)" (if f > 0 && r = 1 && bad = 0 then 1 else 0) bad
    gttStoreBatch (pbatch + 4096) (dva + 512) 64 7000
    let f2 = gttExec rr cid GT_RCS batch (bva + 4096) dst 0
    let r2 = gttWait rr f2
    let bad2 = gttCheckStores (pdst + 512) 64 7000
    gttResult "rcs batch (PPGTT stores)" (if f2 > 0 && r2 = 1 && bad2 = 0 then 1 else 0) bad2
    boCpuUnmap batch
    boCpuUnmap dst
    boRelease batch
    boRelease dst

// Client 2 writes to an address that is mapped only in client 1's PPGTT.
let gttIsolation (rr: int) (cid1: int) =
    let cid2 = gttOpen rr
    let victim = gttBoNew rr cid1 4096
    let vva = gttMap rr cid1 victim
    let pv = boCpuMap victim
    ptrWrite32 pv 0x5AFE
    let batch = gttBoNew rr cid2 4096
    let bva = gttMap rr cid2 batch
    let pb = boCpuMap batch
    gttStoreBatch pb vva 4 0xBAD0
    let f = gttExec rr cid2 GT_BCS batch bva 0 0
    let r = gttWait rr f
    let untouched = if ptrRead32 pv = 0x5AFE then 1 else 0
    gttResult "isolation (foreign VA faults, job fails)" (if r = -1 && untouched = 1 && gtFaults > 0 then 1 else 0) (r * 10 + untouched)
    // client 1 is unaffected
    let ok2 = gttFill rr victim 64 0 0 16 16 0x0F0F0F0F
    let r2 = gttWait rr ok2
    gttResult "isolation (other client still runs)" (if r2 = 1 && ptrRead32 pv = 0x0F0F0F0F then 1 else 0) r2
    boCpuUnmap victim
    boCpuUnmap batch
    let _ = gttClose rr cid2
    boRelease victim
    boRelease batch

let gttWaitResets (r0: int) =
    let t0 = cpuRdtsc ()
    while gtResets <= r0 && cpuRdtsc () - t0 < gtUs 2000000 do yield_ ()
    if gtResets > r0 then 1 else 0

// A batch that never ends: hangcheck, engine reset, the job (and the
// jobs queued behind it on that context) fail; other clients keep running;
// the timeline stays monotonic.
let gttHang (rr: int) (cid1: int) =
    let cid3 = gttOpen rr
    let batch = gttBoNew rr cid3 4096
    let sem = gttBoNew rr cid3 4096
    let bva = gttMap rr cid3 batch
    let _ = gttMap rr cid3 sem                          // referenced by the jobs
    let pb = boCpuMap batch
    gttHangBatch pb bva
    let resets0 = gtResets
    let f1 = gttExec rr cid3 GT_BCS batch bva sem 0
    let f2 = gttExec rr cid3 GT_BCS batch bva sem 0     // queued behind the hang
    let refs0 = boRefs sem
    let r1 = gttWait rr f1
    let r2 = gttWait rr f2
    // under GuC the engine reset follows the ban (preemption timeout)
    let reset = gttWaitResets resets0
    gttResult "hang -> engine reset, guilty fences error" (if r1 = -1 && r2 = -1 && reset = 1 then 1 else 0) (r1 * 10 + r2)
    gttResult "hang: job references released" (if boRefs sem < refs0 then 1 else 0) (boRefs sem)
    // a later job of the banned context errors at once; seqnos keep growing
    let f3 = gttExec rr cid3 GT_BCS batch bva 0 0
    let r3 = gttWait rr f3
    gttResult "banned ctx: new job errors, seqno monotonic" (if r3 = -1 && fenceSeqGe (fenceSeq f3) (fenceSeq f2 + 1) = 1 then 1 else 0) r3
    // an innocent client on the same engine
    let other = gttBoNew rr cid1 4096
    let fo = gttFill rr other 64 0 0 16 16 0x01020304
    let ro = gttWait rr fo
    gttResult "after reset: other client completes" (if ro = 1 && ptrRead32 (boCpuMap other) = 0x01020304 then 1 else 0) ro
    boCpuUnmap other
    boCpuUnmap batch
    let _ = gttClose rr cid3
    boRelease batch
    boRelease sem
    boRelease other

// ---- discrete paths on a carve-out "LMEM" region (GPU_DEV_TEST_LMEM) ----
// 2 MiB of system memory registered as a device-local region: the lower 1 MiB
// is the "CPU-visible BAR", the upper half is not CPU visible.  Clears and
// migrations run on the GT blitter through the generic hooks, exactly the
// paths a DG2 LMEM region takes (placement, BAR access, migrate, evict).
let mutable gttLmDev = 0
let mutable gttLmBase = 0
let gttLmSetup () =
    let h = bufAlloc 2097152
    if h <> 0 then
        gttLmBase <- bufAddr h
        bufFill h 0 2097152 0xAB              // garbage: clears must be real
        let d = gpuDevRegister GPU_DEV_TEST_LMEM GPU_DF_SYS_COHERENT
        if d <> 0 then
            gdSetCopyKind d (1)
            gpuDevSetOwner d gtProcPid          // its engine is the GT proc's blitter
            gpuDevSetLmem d (int64 gttLmBase) 2097152L (paddrOf (int64 gttLmBase)) 1048576L (kptrOf (int64 gttLmBase))
            gttLmDev <- d

let gttBoNewOn (rr: int) (cid: int) (bytes: int) (place: int) (dev: int) =
    gttA0 ()
    gttArgs.[0] <- cid
    gttArgs.[1] <- bytes
    gttArgs.[2] <- place
    gttArgs.[3] <- dev
    gtcCall rr GT_BO_NEW gttArgs 4

let gttMigrate (rr: int) (bo: int) (target: int) =
    gttA0 ()
    gttArgs.[0] <- bo
    gttArgs.[1] <- target
    gtcCall rr GT_BO_MIGRATE gttArgs 2

let gttCountNe (a: int) (bytes: int) (v: int) =
    let mutable bad = 0
    let mutable i = 0
    while i < bytes do
        if ptrRead32 (a + i) <> v then bad <- bad + 1
        i <- i + 4
    bad

let gttCountPat (a: int) (bytes: int) (seed: int) =
    let mutable bad = 0
    let mutable i = 0
    while i < bytes / 4 do
        if ptrRead32 (a + i * 4) <> ((i * ((0x9E37 <<< 16) ||| 0x79B1) + seed) &&& gpuM32) then bad <- bad + 1
        i <- i + 1
    bad

// The placement test: CPU-visible VRAM, BAR access, blitter clear.
let gttLmPlace (rr: int) (cid: int) =
    let v = gttBoNewOn rr cid 65536 (BO_VRAM ||| BO_CPU_ACCESS) gttLmDev
    let cpu = boCpuMap v
    let off = boLmemOff v
    let f = boField v boOWFence
    let r = gttWait rr f
    gttResult "lmem: CPU_ACCESS bo in the BAR window, cleared" (if v > 0 && boIsVram v = 1 && cpu = gttLmBase + off && off + 65536 <= 1048576 && r >= 0 && gttCountNe cpu 65536 0 = 0 then 1 else 0) off
    boCpuUnmap v
    let w = gttBoNewOn rr cid 262144 BO_VRAM gttLmDev
    let f2 = boField w boOWFence
    let r2 = gttWait rr f2
    let off2 = boLmemOff w
    let hidden = gttLmBase + off2
    gttResult "lmem: device-only bo above the BAR, no CPU map, blitter-cleared" (if w > 0 && off2 >= 1048576 && boCpuMap w = 0 && r2 = 1 && f2 <> 0 && gttCountNe hidden 262144 0 = 0 then 1 else 0) off2
    boRelease v
    boRelease w

// SYS -> VRAM -> SYS with the copy engine; data survives both moves.
let gttLmMigrate (rr: int) (cid: int) =
    let b = gttBoNewOn rr cid 131072 (BO_ANY ||| BO_CPU_ACCESS) gtDev
    let p = boCpuMap b
    gttPattern p 131072 777
    boCpuUnmap b
    // created on the iGPU device (no LMEM): rebind it to the region's device
    boSetField b boODev gttLmDev
    let m1 = gttMigrate rr b BO_VRAM
    let r1 = gttWait rr (boField b boOWFence)
    let bad1 = gttCountPat (gttLmBase + boLmemOff b) 131072 777
    gttResult "migrate SYS -> VRAM (blitter copy, fenced)" (if m1 = 1 && boIsVram b = 1 && r1 = 1 && bad1 = 0 then 1 else 0) (bad1 + 100000 * (m1 + 2) + 1000000 * (r1 + 2) + 10000000 * boIsVram b)
    let m2 = gttMigrate rr b BO_SYS
    let r2 = gttWait rr (boField b boOWFence)
    let p2 = boCpuMap b
    let bad2 = gttCountPat p2 131072 777
    gttResult "migrate VRAM -> SYS (data intact, LMEM reclaimed)" (if m2 = 1 && boIsVram b = 0 && r2 = 1 && bad2 = 0 then 1 else 0) (bad2 + 100000 * (m2 + 2) + 1000000 * (r2 + 2) + 10000000 * boIsVram b)
    boCpuUnmap b
    // a mapped (pinned) BO never moves
    let va = gttMap rr cid b
    let m3 = gttMigrate rr b BO_VRAM
    gttResult "migrate refuses a pinned (GPU-mapped) bo" (if va <> 0 && m3 = 0 && boIsVram b = 0 then 1 else 0) m3
    gttA0 ()
    gttArgs.[0] <- cid
    gttArgs.[1] <- b
    let _ = gtcCall rr GT_BO_UNMAP gttArgs 2
    boRelease b

// Fill the region with ANY bos, then ask for VRAM-only: an idle ANY bo is
// evicted to SYS (data kept) to make room.
let gttLmEvict (rr: int) (cid: int) =
    let bos : int[] = Array.zeroCreate 8
    let mutable n = 0
    while n < 4 do
        bos.[n] <- gttBoNewOn rr cid 524288 (if n = 0 then BO_ANY ||| BO_CPU_ACCESS else BO_ANY) gttLmDev
        n <- n + 1
    // stamp bo 0 through the BAR (CPU visible) so eviction must preserve it
    let p0 = boCpuMap bos.[0]
    let r0 = gttWait rr (boField bos.[0] boOWFence)
    if p0 <> 0 then gttPattern p0 524288 4242
    boCpuUnmap bos.[0]
    let mutable vram = 0
    n <- 0
    while n < 4 do
        let _ = gttWait rr (boField bos.[n] boOWFence)
        vram <- vram + boIsVram bos.[n]
        n <- n + 1
    let ev0 = gpuEvictions
    let big = gttBoNewOn rr cid 524288 BO_VRAM gttLmDev
    let _ = gttWait rr (boField big boOWFence)
    let mutable evicted = -1
    n <- 0
    while n < 4 do
        if evicted < 0 && boIsVram bos.[n] = 0 then evicted <- n
        n <- n + 1
    let keep = if evicted = 0 then gttCountPat (boCpuMap bos.[0]) 524288 4242 else 0
    if evicted = 0 then boCpuUnmap bos.[0]
    gttResult "evict: VRAM-only alloc evicts an idle ANY bo to SYS" (if r0 >= 0 && vram = 4 && big > 0 && boIsVram big = 1 && gpuEvictions > ev0 && evicted >= 0 && keep = 0 then 1 else 0) (vram * 100 + evicted * 10 + keep)
    n <- 0
    while n < 4 do
        boRelease bos.[n]
        n <- n + 1
    boRelease big
    gttResult "lmem: all chunks returned" (if (gdLmemFree gttLmDev) = 2097152L then 1 else 0) (int (gdLmemFree gttLmDev))

let gttLmem (rr: int) (cid: int) =
    if gttLmDev = 0 then gttResult "lmem carve-out" 0 0
    else
    gttLmPlace rr cid
    gttLmMigrate rr cid
    gttLmEvict rr cid

// ---- compute: G4's GKP sample kernels on rcs0, checked against the CPU ----
// 256 x i32 per buffer, 4 groups of 64 (SIMD16, 4 threads per group).
let gttCompBuf (rr: int) (cid: int) (vas: int[]) (bos: int[]) (i: int) =
    bos.[i] <- gttBoNew rr cid 4096
    vas.[i] <- gttMap rr cid bos.[i]

let gttCompWant (which: int) (i: int) =
    let x = i * 7 + 1
    let y = 1000 - i * 3
    if which = 0 then 3 * i + 7
    elif which = 1 then x + y
    else 5 * x + y

let gttCompOut (which: int) (a: int) (b: int) (bos: int[]) =
    if which = 0 then a
    elif which = 1 then boCpuMap bos.[2]
    else b

let gttCompRun (rr: int) (cid: int) (name: string) (p: int64[]) (nb: int) (which: int) =
    let bos : int[] = Array.zeroCreate 4
    let vas : int[] = Array.zeroCreate 4
    let mutable i = 0
    while i < nb do
        gttCompBuf rr cid vas bos i
        i <- i + 1
    let a = boCpuMap bos.[0]
    let b = if nb > 1 then boCpuMap bos.[1] else 0
    i <- 0
    while i < 256 do
        ptrWrite32 (a + i * 4) (i * 7 + 1)
        if b <> 0 then ptrWrite32 (b + i * 4) (1000 - i * 3)
        i <- i + 1
    let ko = gtcLoadKernel rr cid p
    match ko with
    | None -> gttResult name 0 -1
    | Some k ->
        let f = gtcDispatch rr k bos vas nb 4
        let r = gttWait rr f
        let outp = gttCompOut which a b bos
        let mutable bad = 0
        i <- 0
        while i < 256 do
            if gtSx32 (ptrRead32 (outp + i * 4)) <> gttCompWant which i then bad <- bad + 1
            i <- i + 1
        gttResult name (if f > 0 && r = 1 && bad = 0 then 1 else 0) (bad + (if r = 1 then 0 else 1000))
        boRelease k.Isa
        boRelease k.State
        boRelease k.Batch
    i <- 0
    while i < nb do
        boRelease bos.[i]
        i <- i + 1

let gttCompute (rr: int) (cid: int) =
    gttCompRun rr cid "compute gkp_fill_i32 (GPGPU_WALKER)" gkp_fill_i32 1 0
    gttCompRun rr cid "compute gkp_vadd_i32" gkp_vadd_i32 3 1
    gttCompRun rr cid "compute gkp_saxpy_i32" gkp_saxpy_i32 2 2

// ---- compositor API (typed messages, gt_comp.fs) ----
let gttPx (bo: int) (pitch: int) (x: int) (y: int) = (ptrRead32 (boCpuAddrAt bo (y * pitch + x * 4))) &&& gpuM32
let gttPxX (bo: int) (pitch: int) (x: int) (y: int) =
    let bx = x * 4
    (ptrRead32 (boCpuAddrAt bo ((y / 8) * pitch * 8 + (bx / 512) * 4096 + (y % 8) * 512 + bx % 512))) &&& gpuM32
let gttSrcPat (x: int) (y: int) = (((x * 7 + y * 131) &&& 0xFFFFFF) ||| (0x80 <<< 24)) &&& gpuM32

// Mismatches in the copied rect (dst at dx,dy from src at sx,sy) of a linear dst.
let mutable gttDbgN = 0
let gttDbg (x: int) (y: int) (got: int) (want: int) =
    if gttDbgN < 6 then
        gttDbgN <- gttDbgN + 1
        putS "[GT-T] px "
        putd x
        putS ","
        putd y
        putS " got="
        putx got
        putS " want="
        putx want
        nl ()

let gttCheckCopy (src: int) (dst: int) (dpitch: int) (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) (tiled: int) =
    let mutable bad = 0
    let mutable y = 0
    while y < h do
        let mutable x = 0
        while x < w do
            let want = gttSrcPat (sx + x) (sy + y)
            let got = if tiled = 1 then gttPxX dst dpitch (dx + x) (dy + y) else gttPx dst dpitch (dx + x) (dy + y)
            if got <> want then
                bad <- bad + 1
                gttDbg (dx + x) (dy + y) got want
            x <- x + 1
        y <- y + 1
    bad

let gttCheckFill (dst: int) (pitch: int) (x0: int) (y0: int) (w: int) (h: int) (v: int) (tiled: int) =
    let mutable bad = 0
    let mutable y = 0
    while y < h do
        let mutable x = 0
        while x < w do
            let got = if tiled = 1 then gttPxX dst pitch (x0 + x) (y0 + y) else gttPx dst pitch (x0 + x) (y0 + y)
            if got <> (v &&& gpuM32) then
                bad <- bad + 1
                gttDbg (x0 + x) (y0 + y) got v
            x <- x + 4
        y <- y + 4
    bad

let gttSrcFill (src: int) =
    let mutable y = 0
    while y < 256 do
        let mutable x = 0
        while x < 256 do
            ptrWrite32 (boCpuAddrAt src (y * 1024 + x * 4)) (gttSrcPat x y)
            x <- x + 1
        y <- y + 1
    boCpuFlush src

let gttCompLinear (rr: int) (cid: int) (fb: int) (src: int) =
    gttDbgN <- 0
    let pitch = 7680
    let m = gtbNew cid rr 0
    gtbFill m 0 fb pitch 1920 1080 0 0 0 1920 1080 0xFF102030
    gtbCopy m 1 src 1024 256 256 fb pitch 1920 1080 0 10 20 100 200 64 32
    gtbFill m 2 fb pitch 1920 1080 0 1900 1070 100 100 0xFF00FF00      // clipped to 20 x 10
    let f = gtbSubmit m 3 rr
    let r = if f > 0 then gttWait rr f else -9
    let bad = gttCheckCopy src fb pitch 10 20 100 200 64 32 0
    let badF = gttCheckFill fb pitch 0 0 96 196 0xFF102030 0 + gttCheckFill fb pitch 1900 1070 20 10 0xFF00FF00 0
    gttResult "comp batch: fill + copy into a chunked 8 MiB scanout BO, clipped" (if r = 1 && bad = 0 && badF = 0 then 1 else 0) (bad * 1000 + badF * 10 + (r + 2))

let gttCompTiled (rr: int) (cid: int) (src: int) =
    gttDbgN <- 0
    let t = gtcAlloc rr cid (512 * 64) 0
    let m = gtbNew cid rr 0
    gtbFill m 0 t 512 128 64 1 5 3 50 40 0xFFABCDEF
    gtbCopy m 1 src 1024 256 256 t 512 128 64 1 0 0 70 9 40 30
    let f = gtbSubmit m 2 rr
    let r = if f > 0 then gttWait rr f else -9
    let bad = gttCheckCopy src t 512 0 0 70 9 40 30 1
    let badF = gttCheckFill t 512 5 3 50 40 0xFFABCDEF 1
    gttResult "comp batch: X-tiled fill (XY_COLOR_BLT) + copy (XY_FAST_COPY_BLT)" (if t > 0 && r = 1 && bad = 0 && badF = 0 then 1 else 0) (bad * 1000 + badF * 10 + (r + 2))
    let _ = gtcFree rr cid t
    ()

// Hostile requests: out-of-bounds surface, a foreign handle, a bad kernel id.
let gttCompHostile (rr: int) (cid: int) (src: int) =
    let m1 = gtbNew cid rr 0
    gtbFill m1 0 src 1024 256 300 0 0 0 10 10 0xFFFFFFFF           // 300 rows > BO
    let r1 = gtbSubmit m1 1 rr
    let other = gtcOpenT rr
    let m2 = gtbNew other rr 0
    gtbFill m2 0 src 1024 256 256 0 0 0 10 10 0xFFFFFFFF           // not other's BO
    let r2 = gtbSubmit m2 1 rr
    let m3 = gtbNew cid rr 0
    gtbKernel m3 0 7 1 0 0 8 8
    gtbKSurf m3 0 0 src 0 1024 GT_FMT_ARGB 256 256 0
    let r3 = gtbSubmit m3 1 rr
    let intact = if gttPx src 1024 0 0 = gttSrcPat 0 0 then 1 else 0
    gttResult "comp rejects hostile ops (bounds, foreign handle, bad kernel)" (if r1 = GT_E_ARG && r2 = GT_E_ARG && r3 = GT_E_ARG && intact = 1 then 1 else 0) (r1 * 100 + r2 * 10 + r3)

// Two-engine batch: fill (bcs), kernel (rcs), fill (bcs); `fault` = 1
// injects a page fault into the first part.  Returns the wait status; the
// second fill's pixel is left in gttTwoPx.
let gttTwoPx : int[] = Array.zeroCreate 2
let gttTwoEngine (rr: int) (cid: int) (kid: int) (dst: int) (kb: int) (fault: int) =
    gttA0 ()
    if fault = 1 then
        let _ = gtcCall rr GT_TEST_FAULT gttArgs 0
        ()
    let m = gtbNew cid rr 0
    gtbFill m 0 dst 1024 256 64 0 0 0 16 16 0xFF111111
    gtbKernel m 1 kid 1 0 0 64 1
    gtbKSurf m 1 0 kb 0 256 GT_FMT_ARGB 64 1 0
    gtbFill m 2 dst 1024 256 64 0 32 0 16 16 0xFF222222
    let f = gtbSubmit m 3 rr
    let r = if f > 0 then gttWait rr f else f - 100
    gttTwoPx.[0] <- gttPx dst 1024 0 0
    gttTwoPx.[1] <- gttPx dst 1024 32 0
    r

let gttCompEngines (rr: int) =
    gttDbgN <- 0
    let c1 = gtcOpenT rr
    let kid = gtcKLoadPkg rr c1 gkp_fill_i32
    let dst = gtcAlloc rr c1 (1024 * 64) 0
    let kb = gtcAlloc rr c1 65536 0
    let r1 = gttTwoEngine rr c1 kid dst kb 0
    gttResult "comp: two-engine batch (bcs, rcs, bcs) in order, one fence" (if kid > 0 && r1 = 1 && gttTwoPx.[0] = (0xFF111111 &&& gpuM32) && gttTwoPx.[1] = (0xFF222222 &&& gpuM32) then 1 else 0) (kid * 1000 + (r1 + 200))
    let c2 = gtcOpenT rr
    let kid2 = gtcKLoadPkg rr c2 gkp_fill_i32
    let dst2 = gtcAlloc rr c2 (1024 * 64) 0
    let kb2 = gtcAlloc rr c2 65536 0
    let r2 = gttTwoEngine rr c2 kid2 dst2 kb2 1
    gttResult "comp: fault in part 1 errors the batch fence, later parts dropped" (if r2 = -1 && gttTwoPx.[1] = 0 && gtsBatchErrors > 0 then 1 else 0) (r2 * 10 + (if gttTwoPx.[1] = 0 then 0 else 1))

let gttComp (rr: int) =
    let cid = gtcOpenT rr
    let fb = if cid > 0 then gtcAlloc rr cid (7680 * 1080) BO_SCANOUT else 0
    let g = if fb > 0 then gtcGgtt rr cid fb else -1
    gttResult "comp: typed open + scanout BO with a GGTT binding" (if cid > 0 && fb > 0 && g >= gtGgttBase && boIsChunked fb = 1 then 1 else 0) g
    let src = if cid > 0 then gtcAlloc rr cid (1024 * 256) 0 else 0
    if fb > 0 && src > 0 then
        gttSrcFill src
        gttCompLinear rr cid fb src
        gttCompTiled rr cid src
        gttCompHostile rr cid src
        let a = gtcFree rr cid fb
        let b = gtcFree rr cid src
        gttResult "comp: BOs freed, GGTT binding released" (if a = 0 && b = 0 && boValid fb = 0 then 1 else 0) (a * 10 + b)
    gttCompEngines rr

let gttMain () =
    putS "[GT-T] start\n"
    let rr = gtcRingNew ()
    let cid = gttOpen rr
    if cid <= 0 then gttResult "open" 0 cid
    else
    gttResult "open" 1 0
    gttBlits rr cid
    gttBatches rr cid
    gttIsolation rr cid
    gttCompute rr cid
    gttComp rr
    gttHang rr cid
    gttLmem rr cid
    let _ = gttClose rr cid
    gttA0 ()
    let _ = gtcCall rr GT_STATS gttArgs 0
    putS "[GT-T] done pass="
    putd gttPass
    putS " fail="
    putd gttFail
    nl ()

// Kernel hook: GT owner proc, plus the self-test when asked for.
let gtBoot () =
    if intelBar0 <> 0 then
        gtStart ()
        if fwcfgFind "opt/fsc/gttest" <> 0 then
            gtsTestKnob <- 1
            gttLmSetup ()
            let p = spawnWith 0 0 0 (fun () -> gttMain ())
            putS "[GT-T] test pid="
            putd p
            nl ()
