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
let gttCountNot (bas: KPtr) (pitch: int) (x: int) (y: int) (w: int) (h: int) (argb: int) =
    let mutable bad = 0
    let mutable r = 0
    while r < h do
        let row = kAdd bas (((y + r) * pitch + x * 4) * 1<bytes>)
        let mutable i = 0
        while i < w do
            if kRd32 row ((i * 4) * 1<bytes>) <> argb then bad <- bad + 1
            i <- i + 1
        r <- r + 1
    bad

let gttPattern (bas: KPtr) (bytes: int) (seed: int) =
    let mutable i = 0
    while i < bytes / 4 do
        kWr32 bas ((i * 4) * 1<bytes>) ((i * ((0x9E37 <<< 16) ||| 0x79B1) + seed) &&& gpuM32)
        i <- i + 1

// dst rect == src rect (both pitch-linear 32 bpp)
let gttCountDiff (s: KPtr) (spitch: int) (sx: int) (sy: int) (d: KPtr) (dpitch: int) (dx: int) (dy: int) (w: int) (h: int) =
    let mutable bad = 0
    let mutable r = 0
    while r < h do
        let mutable i = 0
        while i < w do
            if kRd32 s (((sy + r) * spitch + (sx + i) * 4) * 1<bytes>) <> kRd32 d (((dy + r) * dpitch + (dx + i) * 4) * 1<bytes>) then bad <- bad + 1
            i <- i + 1
        r <- r + 1
    bad

// ---- batches (written by the client on the CPU, executed from its PPGTT) ----
let gttB (pos: int[]) (bas: KPtr) (v: int) =
    kWr32 bas (pos.[0] * 1<bytes>) v
    pos.[0] <- pos.[0] + 4

// n stores of value (seed + i) to dstVa + 4 i, then BB_END.
let gttStoreBatch (b: KPtr) (dstVa: GpuVa) (n: int) (seed: int) =
    let pos = Array.zeroCreate<int> 1
    let mutable i = 0
    while i < n do
        gttB pos b MI_STORE_DWORD_IMM
        let addr = int64 (gpuVaAdd dstVa ((4 * i) * 1<bytes>))
        gttB pos b (int (addr &&& 4294967295L))
        gttB pos b (int (addr >>> 32))
        gttB pos b (seed + i)
        i <- i + 1
    gttB pos b MI_BB_END
    gttB pos b 0

let gttCheckStores (d: KPtr) (n: int) (seed: int) =
    let mutable bad = 0
    let mutable i = 0
    while i < n do
        if kRd32 d ((4 * i) * 1<bytes>) <> seed + i then bad <- bad + 1
        i <- i + 1
    bad

// A non-preemptible spinner exercises both execlists hangcheck and GuC's
// preemption-timeout reset.
let gttHangBatch (b: KPtr) (va: GpuVa) =
    let pos = Array.zeroCreate<int> 1
    gttB pos b MI_BB_START_PPGTT
    gttB pos b (int (int64 va &&& 4294967295L))
    gttB pos b (int (int64 va >>> 32))
    gttB pos b MI_BB_END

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
    if bva = gpuVaOf 0L || dva = gpuVaOf 0L then gttResult "ppgtt-map" 0 0
    else
    gttResult "ppgtt-map" 1 0
    let pbatch = boCpuMap batch
    let pdst = boCpuMap dst
    gttStoreBatch pbatch dva 64 1000
    let f = gttExec rr cid GT_BCS batch bva dst 0
    let r = gttWait rr f
    let bad = gttCheckStores pdst 64 1000
    gttResult "bcs batch (PPGTT stores)" (if f > 0 && r = 1 && bad = 0 then 1 else 0) bad
    gttStoreBatch (kAdd pbatch 4096<bytes>) (gpuVaAdd dva 512<bytes>) 64 7000
    let f2 = gttExec rr cid GT_RCS batch (gpuVaAdd bva 4096<bytes>) dst 0
    let r2 = gttWait rr f2
    let bad2 = gttCheckStores (kAdd pdst 512<bytes>) 64 7000
    gttResult "rcs batch (PPGTT stores)" (if f2 > 0 && r2 = 1 && bad2 = 0 then 1 else 0) bad2
    boCpuUnmap batch
    boCpuUnmap dst
    boRelease batch
    boRelease dst

// Run a VCS-only packet before the stores: routing this batch to RCS/BCS
// must not accidentally pass as it could with MI commands alone.
let gttVcs (rr: int) (cid: int) =
    let batch = gttBoNew rr cid 4096
    let dst = gttBoNew rr cid 4096
    let bva = gttMap rr cid batch
    let dva = gttMap rr cid dst
    if bva = gpuVaOf 0L || dva = gpuVaOf 0L then gttResult "vcs batch (MFX_WAIT, PPGTT stores)" 0 0
    else
        let pbatch = boCpuMap batch
        let pdst = boCpuMap dst
        kWr32 pbatch 0<bytes> 0x68000300                     // MFX_WAIT with both media stalls
        kWr32 pbatch 2048<bytes> 0x68000300
        gttStoreBatch (kAdd pbatch 4<bytes>) dva 64 11000
        gttStoreBatch (kAdd pbatch 2052<bytes>) (gpuVaAdd dva 512<bytes>) 64 12000
        let first = gttExec rr cid GT_VCS batch bva dst 0
        let last = gttExec rr cid GT_VCS batch (gpuVaAdd bva 2048<bytes>) dst 0
        let r2 = gttWait rr last
        let r1 = gttWait rr first
        let bad = gttCheckStores pdst 64 11000 + gttCheckStores (kAdd pdst 512<bytes>) 64 12000
        let ok = first > 0 && last > 0 && r1 = 1 && r2 = 1 && bad = 0
        gttResult "vcs batch (MFX_WAIT, PPGTT stores)" (if ok then 1 else 0) bad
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
    kWr32 pv 0<bytes> 0x5AFE
    let batch = gttBoNew rr cid2 4096
    let bva = gttMap rr cid2 batch
    let pb = boCpuMap batch
    gttStoreBatch pb vva 4 0xBAD0
    let f = gttExec rr cid2 GT_BCS batch bva 0 0
    let r = gttWait rr f
    let untouched = if kRd32 pv 0<bytes> = 0x5AFE then 1 else 0
    gttResult "isolation (foreign VA faults, job fails)" (if r = -1 && untouched = 1 && gtFaults > 0 then 1 else 0) (r * 10 + untouched)
    // client 1 is unaffected
    let ok2 = gttFill rr victim 64 0 0 16 16 0x0F0F0F0F
    let r2 = gttWait rr ok2
    gttResult "isolation (other client still runs)" (if r2 = 1 && kRd32 pv 0<bytes> = 0x0F0F0F0F then 1 else 0) r2
    boCpuUnmap victim
    boCpuUnmap batch
    let _ = gttClose rr cid2
    boRelease victim
    boRelease batch

let gttWaitResets (r0: int) =
    let deadline = deadlineInUs 2000000L<us>
    let mutable epoch = gpuFenceEpoch ()
    while gtResets <= r0 && not (deadlinePassed deadline) do
        syncUntil (gpuFenceEvent epoch) deadline |> ignore
        epoch <- gpuFenceEpoch ()
    if gtResets > r0 then 1 else 0

// A non-preemptible spinner: hangcheck, engine reset, the job (and the
// jobs queued behind it on that context) fail; other clients keep running;
// the timeline stays monotonic.
let gttHang (rr: int) (cid1: int) =
    let cid3 = gttOpen rr
    let batch = gttBoNew rr cid3 4096
    let sem = gttBoNew rr cid3 4096
    let bva = gttMap rr cid3 batch
    let _ = gttMap rr cid3 sem
    let pb = boCpuMap batch
    gttHangBatch pb bva
    let resets0 = gtResets
    let f1 = gttExec rr cid3 GT_BCS batch bva sem 0
    let f2 = gttExec rr cid3 GT_BCS batch bva sem 0     // queued behind the hang
    let refs0 = boRefs sem
    let r1 = gttWait rr f1
    let r2 = gttWait rr f2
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
    gttResult "after reset: other client completes" (if ro = 1 && kRd32 (boCpuMap other) 0<bytes> = 0x01020304 then 1 else 0) ro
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
let mutable gttLmBase = kptrNull
let gttLmSetup () =
    let h = bufAlloc 2097152
    if h <> 0 then
        gttLmBase <- bufAddrPtr h
        bufFill h 0 2097152 0xAB              // garbage: clears must be real
        let d = gpuDevRegister GPU_DEV_TEST_LMEM GPU_DF_SYS_COHERENT
        if d <> 0 then
            gdSetCopyKind (d) (1)
            gpuDevSetOwner d gtProcPid          // its engine is the GT proc's blitter
            gpuDevSetLmem d (dmaOfKva gttLmBase) 2097152L<bytes> (paddrOfKva gttLmBase) 1048576L<bytes> gttLmBase
            gttLmDev <- d

let gttBoNewOn (rr: int) (cid: int) (bytes: int) (place: int) (dev: int) =
    let gttArgs = Array.zeroCreate<int> 14
    gttArgs.[0] <- cid
    gttArgs.[1] <- bytes
    gttArgs.[2] <- place
    gttArgs.[3] <- dev
    gtcCall rr GT_BO_NEW gttArgs 4

let gttMigrate (rr: int) (bo: int) (target: int) =
    let gttArgs = Array.zeroCreate<int> 14
    gttArgs.[0] <- bo
    gttArgs.[1] <- target
    gtcCall rr GT_BO_MIGRATE gttArgs 2

let gttCountNe (a: KPtr) (bytes: int) (v: int) =
    let mutable bad = 0
    let mutable i = 0
    while i < bytes do
        if kRd32 a (i * 1<bytes>) <> v then bad <- bad + 1
        i <- i + 4
    bad

let gttCountPat (a: KPtr) (bytes: int) (seed: int) =
    let mutable bad = 0
    let mutable i = 0
    while i < bytes / 4 do
        if kRd32 a ((i * 4) * 1<bytes>) <> ((i * ((0x9E37 <<< 16) ||| 0x79B1) + seed) &&& gpuM32) then bad <- bad + 1
        i <- i + 1
    bad

// The placement test: CPU-visible VRAM, BAR access, blitter clear.
let gttLmPlace (rr: int) (cid: int) =
    let v = gttBoNewOn rr cid 65536 (BO_VRAM ||| BO_CPU_ACCESS) gttLmDev
    let cpu = boCpuMap v
    let off = boLmemOff v
    let f = boField v boOWFence
    let r = gttWait rr f
    gttResult "lmem: CPU_ACCESS bo in the BAR window, cleared" (if v > 0 && boIsVram v = 1 && cpu = kAddL gttLmBase off && off + 65536L<bytes> <= 1048576L<bytes> && r >= 0 && gttCountNe cpu 65536 0 = 0 then 1 else 0) (int off)
    boCpuUnmap v
    let w = gttBoNewOn rr cid 262144 BO_VRAM gttLmDev
    let f2 = boField w boOWFence
    let r2 = gttWait rr f2
    let off2 = boLmemOff w
    let hidden = kAddL gttLmBase off2
    gttResult "lmem: device-only bo above the BAR, no CPU map, blitter-cleared" (if w > 0 && off2 >= 1048576L<bytes> && kIsNull (boCpuMap w) && r2 = 1 && f2 <> 0 && gttCountNe hidden 262144 0 = 0 then 1 else 0) (int off2)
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
    let bad1 = gttCountPat (kAddL gttLmBase (boLmemOff b)) 131072 777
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
    gttResult "migrate refuses a pinned (GPU-mapped) bo" (if va <> gpuVaOf 0L && m3 = 0 && boIsVram b = 0 then 1 else 0) m3
    let gttArgs = Array.zeroCreate<int> 14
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
    if not (kIsNull p0) then gttPattern p0 524288 4242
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
    gttResult "lmem: all chunks returned" (if (gdLmemFree (gttLmDev)) = 2097152L then 1 else 0) (int (gdLmemFree (gttLmDev)))

let gttLmem (rr: int) (cid: int) =
    if gttLmDev = 0 then gttResult "lmem carve-out" 0 0
    else
    gttLmPlace rr cid
    gttLmMigrate rr cid
    gttLmEvict rr cid

// ---- compute: G4's GKP sample kernels on rcs0, checked against the CPU ----
// 256 x i32 per buffer, 4 groups of 64 (SIMD16, 4 threads per group).
let gttCompBuf (rr: int) (cid: int) (vas: GpuVa[]) (bos: int[]) (i: int) =
    bos.[i] <- gttBoNew rr cid 4096
    vas.[i] <- gttMap rr cid bos.[i]

let gttCompWant (which: int) (i: int) =
    let x = i * 7 + 1
    let y = 1000 - i * 3
    if which = 0 then 3 * i + 7
    elif which = 1 then x + y
    else 5 * x + y

let gttCompOut (which: int) (a: KPtr) (b: KPtr) (bos: int[]) =
    if which = 0 then a
    elif which = 1 then boCpuMap bos.[2]
    else b

let gttCompRun (rr: int) (cid: int) (name: string) (p: int64[]) (nb: int) (which: int) =
    let bos : int[] = Array.zeroCreate 4
    let vas : GpuVa[] = Array.zeroCreate 4
    let mutable i = 0
    while i < nb do
        gttCompBuf rr cid vas bos i
        i <- i + 1
    let a = boCpuMap bos.[0]
    let b = if nb > 1 then boCpuMap bos.[1] else kptrNull
    i <- 0
    while i < 256 do
        kWr32 a ((i * 4) * 1<bytes>) (i * 7 + 1)
        if not (kIsNull b) then kWr32 b ((i * 4) * 1<bytes>) (1000 - i * 3)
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
            if sx32 (int64 (kRd32 outp ((i * 4) * 1<bytes>))) <> gttCompWant which i then bad <- bad + 1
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
    let legacy = gtIsGen9Device gpuPciDid
    gttCompRun rr cid "compute gkp_fill_i32 (GPGPU_WALKER)" (if legacy then gen9_gkp_fill_i32 else gkp_fill_i32) 1 0
    gttCompRun rr cid "compute gkp_vadd_i32" (if legacy then gen9_gkp_vadd_i32 else gkp_vadd_i32) 3 1
    gttCompRun rr cid "compute gkp_saxpy_i32" (if legacy then gen9_gkp_saxpy_i32 else gkp_saxpy_i32) 2 2

let gttMain () =
    putS "[GT-T] start\n"
    let rr = gtcRingNew ()
    let cid = gttOpen rr
    if cid <= 0 then gttResult "open" 0 cid
    else
    gttResult "open" 1 0
    if gtVcsAvailable () = 1 then gttVcs rr cid
    gttBlits rr cid
    gttBatches rr cid
    gttIsolation rr cid
    gttCompute rr cid
    gttHang rr cid
    if not (gtIsGen9Device gpuPciDid) then gttLmem rr cid
    let _ = gttClose rr cid
    let gttArgs = Array.zeroCreate<int> 14
    let _ = gtcCall rr GT_STATS gttArgs 0
    putS "[GT-T] done pass="
    putd gttPass
    putS " fail="
    putd gttFail
    nl ()

// Compose the GT owner, plus the legacy hardware diagnostics when requested.
let gtBoot (firmware: FwPort) stallAt =
    let diagnostics = fwcfgFind "opt/fsc/gttest" <> 0
    let port = gtStart firmware diagnostics stallAt
    if diagnostics && gtProcPid >= 0 then
        if not (gtIsGen9Device gpuPciDid) then gttLmSetup ()
        let p = Rt.spawnProc "gt-test" 0 (heapSize 1048576L<bytes>) 0L<bytes> gttMain
        putS "[GT-T] test pid="
        putd (int p)
        nl ()
    port
