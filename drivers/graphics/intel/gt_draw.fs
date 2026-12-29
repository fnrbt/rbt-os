[<AutoOpen>]
module GtDraw

// Shared 3D and compute command writers.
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

// GKP v1 media front end, shared by the driver and native command model.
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
            h <- ((h ^^^ ((v >>> (8 * b)) &&& 0xFF)) * 16777619) &&& (int 4294967295L)
            b <- b + 1
        i <- i + 1
    h

// Only compiled-in packages from the trusted renderer. FNV detects damage,
// not provenance: there is deliberately no package/ISA upload IPC operation.
// Restrict the accepted layout to IntelBackend's buffer-only media ABI.
let gkpCheck gen9 (p: int64[]) =
    let n = Array.length p
    if n < 32 || n > 262144 then 0
    elif gkpDw p 0 <> gkpMagic || gkpDw p 1 <> 1 || gkpDw p 2 <> 128 then 0
    elif gkpDw p 3 <> n * 4 || gkpDw p 7 <> 128 then 0
    elif gkpDw p 5 <> (if gen9 then 900 else 1200) then 0
    elif gkpDw p gkpHSlm <> 0 || gkpDw p gkpHScratch <> 0 || gkpDw p gkpHScratchEnc <> 0 || gkpDw p 14 <> 0 then 0
    elif gkpDw p gkpHCross <> 0 || gkpDw p gkpHPer <> 1 then 0
    else
    let count = gkpDw p gkpHBindCount
    let curbe = 128 + count * 32
    let isa = gkpDw p gkpHIsaOff
    let bytes = gkpDw p gkpHIsaBytes
    let simd = gkpDw p gkpHSimd
    let x = gkpDw p gkpHLocalX
    let y = gkpDw p 9
    let z = gkpDw p 10
    let dim v = v > 0 && v <= 1024 && (v &&& (v - 1)) = 0
    if count < 1 || count > 61 || gkpDw p gkpHBindOff <> 128 then 0
    elif gkpDw p gkpHCurbeOff <> curbe || gkpDw p gkpHCurbeCount <> 1 || gkpDw p gkpHIddOff <> curbe + 16 then 0
    elif isa < curbe + 48 || isa > n * 4 || (isa &&& 63) <> 0 || bytes <= 0 || bytes <> n * 4 - isa || (bytes &&& 15) <> 0 then 0
    elif not (dim x && dim y && dim z) || x * y * z > 1024 then 0
    elif simd <> 8 && simd <> 16 && (gen9 || simd <> 32) then 0
    else
    let lanes = x * y * z
    let threads = (lanes + simd - 1) / simd
    let mask = int ((1L <<< (lanes - simd * (threads - 1))) - 1L)
    let mode = if simd = 8 then 0 elif simd = 16 then 1 else 2
    if threads > 56 || gkpDw p gkpHThreads <> threads || gkpDw p gkpHWalkerSimd <> mode || gkpDw p gkpHRightMask <> mask then 0
    elif gkpFnv p n <> gkpDw p gkpHChecksum then 0
    else
    let mutable prev = -1
    let mutable ok = 1
    let mutable i = 0
    while i < count do
        let j = 32 + i * 8
        let bti = gkpDw p j
        if bti <= prev || bti >= 253 || gkpDw p (j + 1) <> 1 || gkpDw p (j + 2) <> bti || gkpDw p (j + 5) <> 511 then ok <- 0
        prev <- bti
        i <- i + 1
    ok

// Copy `bytes` of the package from byte offset `off` to CPU address `dst`.
let gkpCopy (p: int64[]) (off: int) (bytes: int) (dst: KPtr) =
    let mutable i = 0
    while i < bytes / 4 do
        kWr32 dst ((i * 4) * 1<bytes>) (gkpDw p (off / 4 + i))
        i <- i + 1

// state BO layout (64 KiB): binding table @0x400, surface states @0x800,
// CURBE @0x4800, IDD @0x5000; batch BO separate.
let gtcBtOff = 0x400
let gtcSsOff = 0x800
let gtcCurbeOff = 0x4800
let gtcIddOff = 0x5000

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

// Build the dispatch batch; returns its length in bytes.
let gtcBuildBatch (b: KPtr) (p: int64[]) (stateVa: GpuVa) (isaVa: GpuVa) groupsX groupsY groupsZ (curbeBytes: int) =
    let pos = Array.zeroCreate<int> 1
    let gen9 = gkpDw p 5 = 900
    gtcPipeControl pos b ((1 <<< 20) ||| (1 <<< 12) ||| (1 <<< 5))
    gtcE pos b 0x69040302                              // PIPELINE_SELECT GPGPU
    // CS stall | instruction cache invalidate | state cache invalidate | texture invalidate
    gtcPipeControl pos b ((1 <<< 20) ||| (1 <<< 11) ||| (1 <<< 2) ||| (1 <<< 10))
    gtcSba pos b stateVa isaVa gen9
    // Stay below the physical thread count even on fused-down GT2 parts.
    let threads = 56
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
    gtcE pos b groupsY                                 // Y dimension
    gtcE pos b 0                                       // Z start
    gtcE pos b groupsZ                                 // Z dimension
    gtcE pos b (gkpDw p gkpHRightMask)
    gtcE pos b (int 4294967295L)                                  // bottom mask
    gtcE pos b 0x70040000                              // MEDIA_STATE_FLUSH
    gtcE pos b 0
    gtcPipeControl pos b ((1 <<< 20) ||| (1 <<< 5))    // CS stall | DC flush
    gtcE pos b MI_BB_END
    gtcE pos b 0
    pos.[0]

let gtcComputeState (s: KPtr) p =
    let threads = gkpDw p gkpHThreads
    let curbe = ((threads + 1) &&& ~~~1) * 32
    kZero (kAdd s (gtcCurbeOff * 1<bytes>)) (curbe * 1<bytes>)
    for t = 0 to threads - 1 do kWr32 s ((gtcCurbeOff + 32 * t) * 1<bytes>) t
    let idd = kAdd s (gtcIddOff * 1<bytes>)
    kZero idd 32<bytes>
    kWr32 idd 16<bytes> gtcBtOff
    kWr32 idd 20<bytes> (1 <<< 16)
    kWr32 idd 24<bytes> threads
    curbe

// Gen9 Core, linear BGRA8, single-sample. As in IGT's rendercopy_gen9.c,
// VF assembles complete VUEs in screen coordinates: no VS, perspective
// division or viewport transform. The triangle diagnostic fits in 4 KiB.
// Desktop frames have a shared first page of state, a 16 KiB command area,
// 8 KiB of vertices, and 256 bytes (BT, surface, PS) per quad.
let gt9MaxQuads = 112
let gt9Commands = 4096
let private gt9Vertices = 20480
let private gt9States = 28672
let gt9BatchBytes = gt9States + 256 * gt9MaxQuads
let private gt9Over = 2688
let private gt9Sampler = 2816
let private gt9Bt = 2048
let private gt9Rt = 2112
let private gt9Blend = 2176
let private gt9Cc = 2304
let private gt9CcVp = 2368
let private gt9SfVp = 2432
let private gt9Ps = 2560
let private gt9Vb = 3072

// IGA -p=9: mov (8|M0) r112.0<1>:f 1.0:f, repeated for r113..115
// with the four RGBA float immediates below. The last instruction is
// send (8|M0) null r112 0x5 0x08031400 {EOT}: render cache RT write,
// SIMD8 single source, four payload GRFs, last RT, BTI 0.
let private gt9SolidPs (b: KPtr) offset r g blue a =
    let mutable i = 0
    while i < 4 do
        let p = kAdd b ((offset + i * 16) * 1<bytes>)
        kWr32 p 0<bytes> 0x00600001
        kWr32 p 4<bytes> (0x2E003EE8 + (i <<< 21))
        kWr32 p 8<bytes> 0
        kWr32 p 12<bytes> (if i = 0 then r elif i = 1 then g elif i = 2 then blue else a)
        i <- i + 1
    let send = kAdd b ((offset + 64) * 1<bytes>)
    kWr32 send 0<bytes> 0x05600031
    kWr32 send 4<bytes> 0x20000200
    kWr32 send 8<bytes> 0x06000E00
    kWr32 send 12<bytes> ((0x8803 <<< 16) ||| 0x1400)

// DWordLength is the number of dwords minus two. All omitted payload
// dwords are zero in the freshly cleared command area.
let private gt9State pos b header dw1 =
    gtcE pos b header
    gtcE pos b dw1
    pos.[0] <- pos.[0] + (header &&& 255) * 4

let private gt9Setup pos b =
    gt9State pos b 0x78230000 gt9CcVp
    gt9State pos b 0x78210000 gt9SfVp
    gt9State pos b 0x78300000 0x08010040    // URB VS: 64 x 128B at 32 KiB
    gt9State pos b 0x78310000 0x0A000000    // HS/DS/GS: no entries
    gt9State pos b 0x78320000 0x0A000000
    gt9State pos b 0x78330000 0x0A000000
    gt9State pos b 0x780E0000 (gt9Cc ||| 1)
    gt9State pos b 0x780D0000 0             // MULTISAMPLE: center, 1x
    gt9State pos b 0x78180000 1             // SAMPLE_MASK
    gt9State pos b 0x78520003 0             // WM_HZ_OP
    let constant stage = gt9State pos b (stage ||| (gtMocsWb <<< 9)) 0
    constant 0x78190009                      // CONSTANT_HS
    gt9State pos b 0x781B0007 0             // HS
    gt9State pos b 0x781C0002 0             // TE
    constant 0x781A0009                      // CONSTANT_DS
    gt9State pos b 0x781D0009 0             // DS
    constant 0x78160009                      // CONSTANT_GS
    gt9State pos b 0x78110008 0             // GS
    constant 0x78150009                      // CONSTANT_VS
    gt9State pos b 0x78100007 0             // VS
    gt9State pos b 0x781E0003 0             // STREAMOUT
    gt9State pos b 0x78120002 0             // CLIP: pass through (W=1)
    gt9State pos b 0x781F0004 0x30000820    // SBE: offset/length 1, no varyings
    gt9State pos b 0x78510009 0             // SBE_SWIZ
    gt9State pos b 0x78500003 0x00010000    // RASTER: cull none
    gt9State pos b 0x78130002 0             // SF: no viewport transform
    gt9State pos b 0x78140000 0             // WM: no barycentrics
    constant 0x78170009                      // CONSTANT_PS
    gt9State pos b 0x782F0000 gt9Sampler    // SAMPLER_STATE_POINTERS_PS
    gt9State pos b 0x784E0002 0             // WM_DEPTH_STENCIL
    gt9State pos b 0x78050006 (7 <<< 29)    // DEPTH_BUFFER: SURFTYPE_NULL
    gt9State pos b 0x78070003 0             // HIER_DEPTH_BUFFER
    gt9State pos b 0x78060003 0             // STENCIL_BUFFER
    gt9State pos b 0x78040001 0             // CLEAR_PARAMS

// Positions and color components are IEEE-754 single-precision bit patterns.
let gt9Vertex (b: KPtr) i x y =
    let p = kAdd b ((gt9Vb + i * 16) * 1<bytes>)
    kWr32 p 0<bytes> x
    kWr32 p 4<bytes> y
    kWr32 p 8<bytes> 0
    kWr32 p 12<bytes> 0x3F800000

let private gt9Surface rt (dst: GpuVa) w h pitch =
    let extent = ((h - 1) <<< 16) ||| (w - 1)
    kWr32 rt 0<bytes> ((1 <<< 29) ||| (192 <<< 18) ||| 0x14100) // 2D, BGRA8_UNORM, align4, R/W
    kWr32 rt 4<bytes> (gtMocsWb <<< 25)
    kWr32 rt 8<bytes> extent
    kWr32 rt 12<bytes> (pitch - 1)
    kWr32 rt 28<bytes> 0x09770000          // R,G,B,A selectors 4,5,6,7
    kWr64 rt 32<bytes> (int64 dst)

let private gt9Begin pos b (va: GpuVa) dst w h pitch vb count topology =
    let extent = ((h - 1) <<< 16) ||| (w - 1)
    gt9Surface (kAdd b (gt9Rt * 1<bytes>)) dst w h pitch
    kWr32 b ((gt9CcVp + 4) * 1<bytes>) 0x3F800000
    gtcPipeControl pos b 0x00101020         // CS stall, RT/DC flush
    gtcPipeControl pos b 0x00100C04         // invalidate instruction/texture/state
    gtcE pos b 0x69040300                   // PIPELINE_SELECT: 3D
    gt9State pos b 0x61020001 0             // STATE_SIP
    let mutable cmd = 0x79120000
    while cmd <= 0x79160000 do              // no push constants (VS through PS)
        gt9State pos b cmd 0
        cmd <- cmd + 0x10000
    gtcSba pos b va va true
    gt9Setup pos b
    gtcE pos b 0x79000002                   // DRAWING_RECTANGLE
    gtcE pos b 0
    gtcE pos b extent
    gtcE pos b 0
    gtcE pos b 0x78080003                   // VERTEX_BUFFERS
    gtcE pos b ((gtMocsWb <<< 17) ||| 0x4010)
    gtcE64 pos b (int64 va + int64 vb)
    gtcE pos b (16 * count)
    gtcE pos b 0x78090003                   // VERTEX_ELEMENTS
    gtcE pos b 0x02000000                   // RGBA32_FLOAT, valid, VB0
    gtcE pos b 0x22220000                   // VUE slot 0: zero header
    gtcE pos b 0x02000000
    gtcE pos b 0x11110000                   // VUE slot 1: XYZW
    gt9State pos b 0x784B0000 topology      // VF_TOPOLOGY
    gt9State pos b 0x780C0000 0             // VF: restart off
    gt9State pos b 0x784A0000 0             // VF_SGVS
    gt9State pos b 0x78490001 0             // VF_INSTANCING disabled for both elements
    gt9State pos b 0x78490001 1

let private gt9Draw pos b ps bt textured over start count =
    gt9State pos b 0x78240000 ((if over then gt9Over else gt9Blend) ||| 1)
    gtcE pos b 0x7820000A                   // PS
    gtcE64 pos b (int64 ps)
    gtcE pos b (if textured then (1 <<< 27) ||| (2 <<< 18) else 1 <<< 18)
    gtcE64 pos b 0L                         // no scratch
    gtcE pos b ((62 <<< 23) ||| 1)          // SIMD8 dispatch
    gtcE pos b (2 <<< 16)                   // GRFs 0-1 reserved for header
    gtcE64 pos b 0L
    gtcE64 pos b 0L
    // PS_BLEND mirrors the indirect blend state: ONE, INV_SRC_ALPHA.
    gt9State pos b 0x784D0000 (if over then 0x61986600 else 1 <<< 30)
    gt9State pos b 0x784F0000 (1 <<< 31)    // PS_EXTRA: valid
    gt9State pos b 0x782A0000 bt
    gtcE pos b 0x7B000005                   // 3DPRIMITIVE: sequential, one instance
    gtcE pos b 0
    gtcE pos b count
    gtcE pos b start
    gtcE pos b 1
    gtcE pos b 0
    gtcE pos b 0

// Caller supplies a 4 KiB batch with up to 64 vertices and a target BO.
let gt9BuildTriangles (b: KPtr) (va: GpuVa) (dst: GpuVa) w h pitch count r g blue a =
    kZero b (gt9Vb * 1<bytes>)
    gt9SolidPs b gt9Ps r g blue a
    kWr32 b (gt9Bt * 1<bytes>) gt9Rt
    let pos = Array.zeroCreate<int> 1
    gt9Begin pos b va dst w h pitch gt9Vb count 4
    gt9Draw pos b gt9Ps gt9Bt false false 0 count
    gtcE pos b MI_BB_END

// IGA -p=9. For each SIMD8 dispatch r1.4/5:uw and r1.6/7:uw
// are the two 2x2 subspan origins. Expand to integer pixel positions,
// translate by (source - destination) and fetch mip zero, BTI 1.
// LD_LZ avoids both normalized-coordinate drift and edge filtering.
let private gt9TexturePs b offset dx dy =
    let ins i op dst src imm =
        let p = kAdd b ((offset + i * 16) * 1<bytes>)
        kWr32 p 0<bytes> op
        kWr32 p 4<bytes> dst
        kWr32 p 8<bytes> src
        kWr32 p 12<bytes> imm
    ins 0 0x00600040 0x20401248 0x36480028 0x10101010 // add r2:uw r1.4<2;4,0>:uw ...:v
    ins 1 0x00600040 0x20601248 0x3648002A 0x11001100 // add r3:uw r1.5<2;4,0>:uw ...:v
    ins 2 0x00600040 0x20801228 0x0E8D0040 dx         // add r4:d r2<8;8,1>:uw dx:d
    ins 3 0x00600040 0x20A01228 0x0E8D0060 dy         // add r5:d r3<8;8,1>:uw dy:d
    ins 4 0x02600031 0x2E000208 0x06000080 0x0443A001 // sampler r112 r4, 2 in / 4 out
    ins 5 0x05600031 0x20000200 0x06000E00 ((0x8803 <<< 16) ||| 0x1400)

// Nonnegative integer * 2^-fraction as IEEE single, without kernel FP.
let private gt9Float value fraction =
    if value = 0 then 0
    else
        let mutable v = value
        let mutable e = 127 + 23 - fraction
        while v < 0x800000 do
            v <- v <<< 1
            e <- e - 1
        (e <<< 23) ||| (v &&& 0x7FFFFF)

let gt9FrameBegin (pos: int[]) b va dst w h pitch count =
    pos.[0] <- gt9Commands
    kZero b ((gt9Commands + 2048 + count * 128) * 1<bytes>)
    // ADD, ONE, INV_SRC_ALPHA, clamped UNORM. Both RGB and A use
    // premultiplied source-over, so a transparent texel preserves the RT.
    kWr32 b ((gt9Over + 4) * 1<bytes>) ((1 <<< 31) ||| (1 <<< 26) ||| (19 <<< 21))
    kWr32 b ((gt9Over + 8) * 1<bytes>) 3
    gt9Begin pos b va dst w h pitch gt9Vertices (4 * count) 5

let gt9FrameQuad pos b index src pitch sx sy x y w h color over =
    let bt = gt9States + index * 256
    let ps = bt + 128
    let textured = pitch <> 0
    kWr32 b (bt * 1<bytes>) gt9Rt
    if textured then
        let ss = kAdd b ((bt + 64) * 1<bytes>)
        kZero ss 64<bytes>
        kWr32 b ((bt + 4) * 1<bytes>) (bt + 64)
        gt9Surface ss src (sx + w) (sy + h) pitch
        gt9TexturePs b ps (sx - x) (sy - y)
    else
        let channel shift = gt9Float ((((color >>> shift) &&& 255) <<< 22) / 255) 22
        gt9SolidPs b ps (channel 16) (channel 8) (channel 0) (channel 24)
    let vertices = kAdd b ((gt9Vertices - gt9Vb + index * 64) * 1<bytes>)
    let l = gt9Float x 0
    let t = gt9Float y 0
    let r = gt9Float (x + w) 0
    let bottom = gt9Float (y + h) 0
    gt9Vertex vertices 0 l t
    gt9Vertex vertices 1 r t
    gt9Vertex vertices 2 l bottom
    gt9Vertex vertices 3 r bottom
    gt9Draw pos b ps bt textured over (index * 4) 4

let gt9FrameEnd pos b = gtcE pos b MI_BB_END
