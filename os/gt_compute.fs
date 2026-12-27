[<AutoOpen>]
module GtCompute

// ============================================================================
// Compute dispatch from GKP v1 kernel packages (G4, ../gpu docs/gkp.md),
// client side (track J3).
// ============================================================================
// A client loads a package (dwords), puts the ISA in an instruction BO,
// builds binding table + RENDER_SURFACE_STATEs, CURBE and the interface
// descriptor in a state BO and the dispatch batch in a batch BO, all mapped
// into its own PPGTT, and submits the batch on rcs0 (GT_EXEC).  The buffers
// it binds are BOs; the job holds them until its fence signals.
//
// Batch (gkp.md "Dispatch recipe", Mesa gen12 genxml layouts):
//   PIPELINE_SELECT(GPGPU), PIPE_CONTROL(CS stall, IC/state invalidate),
//   STATE_BASE_ADDRESS, MEDIA_VFE_STATE, MEDIA_CURBE_LOAD,
//   MEDIA_INTERFACE_DESCRIPTOR_LOAD, GPGPU_WALKER, MEDIA_STATE_FLUSH,
//   PIPE_CONTROL(CS stall, DC flush), MI_BATCH_BUFFER_END.

// header dword indices
let gkpMagic = 0x31504B47
let gkpHSimd = 6
let gkpHLocalX = 8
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

let gkpDw (p: int64[]) (i: int) = int p.[i]

// FNV-1a 32 over the package bytes with the checksum dword taken as 0.
let gkpFnv (p: int64[]) (dwords: int) =
    let mutable h = ((0x811C <<< 16) ||| 0x9DC5)
    let mutable i = 0
    while i < dwords do
        let v = if i = gkpHChecksum then 0 else gkpDw p i
        let mutable b = 0
        while b < 4 do
            h <- ((h ^^^ ((v >>> (8 * b)) &&& 0xFF)) * 16777619) &&& gpuM32
            b <- b + 1
        i <- i + 1
    h

// 1 if the package is a valid GKP v1 that we can dispatch.
let gkpCheck (p: int64[]) =
    let n = Array.length p
    if n < 32 then 0
    elif gkpDw p 0 <> gkpMagic || gkpDw p 1 <> 1 || gkpDw p 2 <> 128 then 0
    elif gkpDw p 3 <> n * 4 then 0
    elif gkpDw p 5 <> (if gtIsGen9Device gpuPciDid then 900 else 1200) then 0
    elif gkpFnv p n <> gkpDw p gkpHChecksum then 0
    elif gkpDw p gkpHIsaOff + gkpDw p gkpHIsaBytes > n * 4 then 0
    elif gkpDw p gkpHIddOff + 32 > n * 4 then 0
    else 1

// Copy `bytes` of the package from byte offset `off` to CPU address `dst`.
let gkpCopy (p: int64[]) (off: int) (bytes: int) (dst: KPtr) =
    let mutable i = 0
    while i < bytes / 4 do
        kWr32 dst ((i * 4) * 1<bytes>) (gkpDw p (off / 4 + i))
        i <- i + 1

// state BO layout (64 KiB): binding table @0x400, surface states @0x800,
// CURBE @0x2000, IDD @0x3000; batch BO separate.
let gtcBtOff = 0x400
let gtcSsOff = 0x800
let gtcCurbeOff = 0x2000
let gtcIddOff = 0x3000

// RAW SURFTYPE_BUFFER surface state for `bytes` at GPU address va.
let gtcSurfBuffer (ss: KPtr) (va: GpuVa) (bytes: int) =
    kZero ss 64<bytes>
    let sz = bytes - 1
    kWr32 ss 0<bytes> ((4 <<< 29) ||| (0x1FF <<< 18))
    kWr32 ss 4<bytes> ((gtMocsWb <<< 1) <<< 24)
    kWr32 ss 8<bytes> ((sz &&& 0x7F) ||| (((sz >>> 7) &&& 0x3FFF) <<< 16))
    kWr32 ss 12<bytes> (((sz >>> 21) &&& 0x7FF) <<< 21)
    kWr32 ss 32<bytes> (int (int64 va &&& 4294967295L))
    kWr32 ss 36<bytes> (int (int64 va >>> 32))

let gtcE (pos: int[]) (b: KPtr) (v: int) =
    kWr32 b (pos.[0] * 1<bytes>) v
    pos.[0] <- pos.[0] + 4
let gtcE64 (pos: int[]) (b: KPtr) (v: int64) =
    gtcE pos b (int (v &&& 4294967295L))
    gtcE pos b (int (v >>> 32))

let gtcSba (pos: int[]) (b: KPtr) (stateVa: GpuVa) (isaVa: GpuVa) gen9 =
    let size = (0xFFFFF <<< 12) ||| 1
    gtcE pos b (0x61010000 ||| (if gen9 then 17 else 20))
    gtcE64 pos b 1L                                    // general state base 0 (modify)
    gtcE pos b 0                                       // stateless data port MOCS
    gtcE64 pos b (int64 stateVa ||| 1L)                // surface state base
    gtcE64 pos b (int64 stateVa ||| 1L)                // dynamic state base
    gtcE64 pos b 1L                                    // indirect object base 0
    gtcE64 pos b (int64 isaVa ||| 1L)                  // instruction base
    gtcE pos b size
    gtcE pos b size
    gtcE pos b size
    gtcE pos b size
    gtcE64 pos b 0L                                    // bindless surface (unmodified)
    gtcE pos b 0
    if not gen9 then
        gtcE64 pos b 0L                                // bindless sampler
        gtcE pos b 0

let gtcPipeControl (pos: int[]) (b: KPtr) (flags: int) =
    gtcE pos b PIPE_CONTROL6
    gtcE pos b flags
    gtcE pos b 0
    gtcE pos b 0
    gtcE pos b 0
    gtcE pos b 0

// Build the dispatch batch; returns its length in bytes.
let gtcBuildBatch (b: KPtr) (p: int64[]) (stateVa: GpuVa) (isaVa: GpuVa) (groupsX: int) (curbeBytes: int) =
    let pos = Array.zeroCreate<int> 1
    let gen9 = gkpDw p 5 = 900
    if gen9 then gtcPipeControl pos b ((1 <<< 20) ||| (1 <<< 12) ||| (1 <<< 5))
    gtcE pos b 0x69040302                              // PIPELINE_SELECT GPGPU
    // CS stall | instruction cache invalidate | state cache invalidate | texture invalidate
    gtcPipeControl pos b ((1 <<< 20) ||| (1 <<< 11) ||| (1 <<< 2) ||| (1 <<< 10))
    gtcSba pos b stateVa isaVa gen9
    // Stay below the physical thread count even on fused-down GT2 parts.
    let threads = if gen9 then 56 else 96 * 7
    // MEDIA_VFE_STATE: scratch enc, max threads minus one, 2 URB
    // entries of 2, CURBE allocation in 256-bit units.
    gtcE pos b (0x70000000 ||| 7)
    gtcE pos b (gkpDw p gkpHScratchEnc)
    gtcE pos b 0
    gtcE pos b (((threads - 1) <<< 16) ||| (2 <<< 8))
    gtcE pos b 0
    gtcE pos b ((2 <<< 16) ||| ((curbeBytes + 31) / 32))
    gtcE pos b 0
    gtcE pos b 0
    gtcE pos b 0
    gtcE pos b (0x70010000 ||| 2)                      // MEDIA_CURBE_LOAD
    gtcE pos b 0
    gtcE pos b curbeBytes
    gtcE pos b gtcCurbeOff
    gtcE pos b (0x70020000 ||| 2)                      // MEDIA_INTERFACE_DESCRIPTOR_LOAD
    gtcE pos b 0
    gtcE pos b 32
    gtcE pos b gtcIddOff
    // GPGPU_WALKER
    gtcE pos b (0x71050000 ||| 13)
    gtcE pos b 0                                       // IDD index 0
    gtcE pos b 0                                       // no indirect data
    gtcE pos b 0
    gtcE pos b (((gkpDw p gkpHWalkerSimd) <<< 30) ||| (gkpDw p gkpHThreads - 1))
    gtcE pos b 0                                       // X start
    gtcE pos b 0
    gtcE pos b groupsX                                 // X dimension
    gtcE pos b 0                                       // Y start
    gtcE pos b 0
    gtcE pos b 1                                       // Y dimension
    gtcE pos b 0                                       // Z start
    gtcE pos b 1                                       // Z dimension
    gtcE pos b (gkpDw p gkpHRightMask)
    gtcE pos b gpuM32                                  // bottom mask
    gtcE pos b 0x70040000                              // MEDIA_STATE_FLUSH
    gtcE pos b 0
    gtcPipeControl pos b ((1 <<< 20) ||| (1 <<< 5))    // CS stall | DC flush
    gtcE pos b MI_BB_END
    gtcE pos b 0
    pos.[0]

// CURBE: cross-thread block, then one per-thread block per thread; KIND 1 =
// thread index.
let gtcBuildCurbe (c: KPtr) (p: int64[]) =
    let cross = gkpDw p gkpHCross * 32
    let per = gkpDw p gkpHPer * 32
    let threads = gkpDw p gkpHThreads
    let total = cross + threads * per
    kZero c (total * 1<bytes>)
    let n = gkpDw p gkpHCurbeCount
    let bas = gkpDw p gkpHCurbeOff / 4
    let mutable k = 0
    while k < n do
        let region = gkpDw p (bas + 4 * k)
        let off = gkpDw p (bas + 4 * k + 1)
        let kind = gkpDw p (bas + 4 * k + 2)
        if region = 1 && kind = 1 then
            let mutable t = 0
            while t < threads do
                kWr32 c ((cross + t * per + off) * 1<bytes>) t
                t <- t + 1
        k <- k + 1
    total

// A loaded kernel: BOs + VAs for one client.
type GtKernel = { Cid: int; Isa: int; IsaVa: GpuVa; State: int; StateVa: GpuVa; Batch: int; BatchVa: GpuVa; Pkg: int64[] }

let gtcLoadKernel (rr: int) (cid: int) (p: int64[]) : GtKernel option =
    if gkpCheck p = 0 then None
    else
    let isa = gttBoNew rr cid 65536
    let st = gttBoNew rr cid 65536
    let bat = gttBoNew rr cid 8192
    if isa <= 0 || st <= 0 || bat <= 0 then None
    else
    gkpCopy p (gkpDw p gkpHIsaOff) (gkpDw p gkpHIsaBytes) (boCpuMap isa)
    boCpuUnmap isa
    let isaVa = gttMap rr cid isa
    let stVa = gttMap rr cid st
    let batVa = gttMap rr cid bat
    Some { Cid = cid; Isa = isa; IsaVa = isaVa; State = st; StateVa = stVa; Batch = bat; BatchVa = batVa; Pkg = p }

// Dispatch with buffer BOs bound at BTI 0..n-1 (bufs = (bo, va) pairs).
let gtcDispatch (rr: int) (k: GtKernel) (bos: int[]) (vas: GpuVa[]) (nb: int) (groupsX: int) =
    let p = k.Pkg
    let s = boCpuMap k.State
    // binding table + surfaces
    let mutable i = 0
    while i < nb do
        gtcSurfBuffer (kAdd s ((gtcSsOff + i * 64) * 1<bytes>)) vas.[i] (boSize bos.[i])
        kWr32 s ((gtcBtOff + i * 4) * 1<bytes>) (gtcSsOff + i * 64)
        i <- i + 1
    let curbe = gtcBuildCurbe (kAdd s (gtcCurbeOff * 1<bytes>)) p
    // IDD: template, then KSP (offset 0 in the ISA BO) and BT pointer
    gkpCopy p (gkpDw p gkpHIddOff) 32 (kAdd s (gtcIddOff * 1<bytes>))
    kWr32 s (gtcIddOff * 1<bytes>) 0
    kWr32 s ((gtcIddOff + 4) * 1<bytes>) 0
    kWr32 s ((gtcIddOff + 16) * 1<bytes>) ((kRd32 s ((gtcIddOff + 16) * 1<bytes>)) ||| (gtcBtOff &&& 0xFFE0))
    boCpuUnmap k.State
    let _ = gtcBuildBatch (boCpuMap k.Batch) p k.StateVa k.IsaVa groupsX curbe
    boCpuUnmap k.Batch
    let gttArgs = Array.zeroCreate<int> 14
    gttArgs.[0] <- k.Cid
    gttArgs.[1] <- GT_RCS
    gttArgs.[2] <- k.Batch
    gttArgs.[3] <- int (int64 k.BatchVa &&& 4294967295L)
    gttArgs.[4] <- int (int64 k.BatchVa >>> 32)
    gttArgs.[5] <- nb + 2
    gttArgs.[6] <- k.Isa
    gttArgs.[7] <- k.State
    let mutable j = 0
    while j < nb && j < 3 do
        gttArgs.[8 + j] <- bos.[j]
        j <- j + 1
    gtcCall rr GT_EXEC gttArgs (8 + nb)
