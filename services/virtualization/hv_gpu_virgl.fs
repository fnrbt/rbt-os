module HvGpuVirgl

// ============================================================================
// Pure-F# virtio-gpu 3D (Virgl) control & command-stream engine.
//
// Spec basis: OASIS VirtIO 1.2 section 5.7 (GPU Device, VIRTIO_GPU_F_VIRGL)
// and Virgl3D wire protocol (virglrenderer src/virgl_protocol.h).
//
// Design invariants:
//   - Matches exact Virtio-GPU constants, status codes, and 32-bit pixel format
//     layouts from services/virtualization/hv_gpu.fs (BGRA8=1, BGRX8=2, ARGB8=3, XRGB8=4, RGBA8=67,
//     XBGR8=68, ABGR8=121, RGBX8=134).
//   - Zero module-level mutable state (all mutable state lives in VirglState).
//   - Zero BCL dependencies beyond System.String(char[]) and arrays so the
//     module compiles identically under dotnet fsi --define:HOST_TEST and
//     rbtc --kernel.
//   - Fail-closed validation on every wire header, capset query, context id,
//     resource quota, overflow-safe 64-bit box/stride extent, attachment
//     isolation across contexts, Virgl command length, opcode, and handle.
// ============================================================================

// ============================================================================
// Virtio-GPU feature bits, header & response codes (matching services/virtualization/hv_gpu.fs)
// ============================================================================

let VIRTIO_GPU_F_VIRGL = 0x1UL

let VIRTIO_GPU_HDR_SIZE = 24
let VIRTIO_GPU_FLAG_FENCE = 1u
let VIRTIO_GPU_MAX_DEBUG_NAME = 64

// Control command types
let VIRTIO_GPU_CMD_RESOURCE_CREATE_2D = 0x0101
let VIRTIO_GPU_CMD_RESOURCE_UNREF = 0x0102
let VIRTIO_GPU_CMD_RESOURCE_ATTACH_BACKING = 0x0106
let VIRTIO_GPU_CMD_RESOURCE_DETACH_BACKING = 0x0107
let VIRTIO_GPU_CMD_GET_CAPSET_INFO = 0x0108
let VIRTIO_GPU_CMD_GET_CAPSET = 0x0109

let VIRTIO_GPU_CMD_CTX_CREATE = 0x0200
let VIRTIO_GPU_CMD_CTX_DESTROY = 0x0201
let VIRTIO_GPU_CMD_CTX_ATTACH_RESOURCE = 0x0202
let VIRTIO_GPU_CMD_CTX_DETACH_RESOURCE = 0x0203
let VIRTIO_GPU_CMD_RESOURCE_CREATE_3D = 0x0204
let VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D = 0x0205
let VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D = 0x0206
let VIRTIO_GPU_CMD_SUBMIT_3D = 0x0207

// Response codes (matching vgOk/vgErr/vgOom/vgInvalid* in services/virtualization/hv_gpu.fs)
let VIRTIO_GPU_RESP_OK_NODATA = 0x1100
let VIRTIO_GPU_RESP_OK_CAPSET_INFO = 0x1102
let VIRTIO_GPU_RESP_OK_CAPSET = 0x1103

let VIRTIO_GPU_RESP_ERR_UNSPEC = 0x1200
let VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY = 0x1201
let VIRTIO_GPU_RESP_ERR_INVALID_SCANOUT_ID = 0x1202
let VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID = 0x1203
let VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID = 0x1204
let VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER = 0x1205

// Request wire sizes
let VIRTIO_GPU_GET_CAPSET_INFO_SIZE = 32
let VIRTIO_GPU_GET_CAPSET_SIZE = 32
let VIRTIO_GPU_RESP_CAPSET_INFO_SIZE = 40
let VIRTIO_GPU_CTX_CREATE_SIZE = 96
let VIRTIO_GPU_CTX_DESTROY_SIZE = 24
let VIRTIO_GPU_CTX_RESOURCE_SIZE = 32
let VIRTIO_GPU_RESOURCE_CREATE_3D_SIZE = 72
let VIRTIO_GPU_RESOURCE_UNREF_SIZE = 32
let VIRTIO_GPU_ATTACH_BACKING_HDR_SIZE = 32
let VIRTIO_GPU_MEM_ENTRY_SIZE = 16
let VIRTIO_GPU_DETACH_BACKING_SIZE = 32
let VIRTIO_GPU_TRANSFER_3D_SIZE = 72
let VIRTIO_GPU_SUBMIT_3D_HDR_SIZE = 32

// Pixel formats (matching vgFormatOk in services/virtualization/hv_gpu.fs)
let VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM = 1
let VIRTIO_GPU_FORMAT_B8G8R8X8_UNORM = 2
let VIRTIO_GPU_FORMAT_A8R8G8B8_UNORM = 3
let VIRTIO_GPU_FORMAT_X8R8G8B8_UNORM = 4
let VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM = 67
let VIRTIO_GPU_FORMAT_X8B8G8R8_UNORM = 68
let VIRTIO_GPU_FORMAT_A8B8G8R8_UNORM = 121
let VIRTIO_GPU_FORMAT_R8G8B8X8_UNORM = 134

// Gallium pipe texture targets
let PIPE_BUFFER = 0
let PIPE_TEXTURE_1D = 1
let PIPE_TEXTURE_2D = 2
let PIPE_TEXTURE_3D = 3
let PIPE_TEXTURE_CUBE = 4
let PIPE_TEXTURE_RECT = 5
let PIPE_TEXTURE_1D_ARRAY = 6
let PIPE_TEXTURE_2D_ARRAY = 7
let PIPE_TEXTURE_CUBE_ARRAY = 8

// Capset negotiation constants
let VIRTIO_GPU_CAPSET_VIRGL = 1
let VIRTIO_GPU_CAPSET_VIRGL2 = 2
let VIRTIO_GPU_CAPSET_VIRGL_VERSION = 1
let VIRTIO_GPU_CAPSET_VIRGL2_VERSION = 2
let VIRTIO_GPU_CAPSET_VIRGL_SIZE = 308
let VIRTIO_GPU_CAPSET_VIRGL2_SIZE = 1408
let VIRTIO_GPU_CAPSET_COUNT = 2

// What an attested worker profile permits. No bits means the profile is invalid.
let private WORKER_POLICY_INVALID = 0
let private WORKER_POLICY_VALID = 1
let private WORKER_POLICY_SCOPED_SHADERS = 2
let private WORKER_POLICY_DEPTH24_STENCIL8 = 4

// The only worker profile decision. Provider bits: 1 = hardware stencil proof,
// 2 = 24 descriptors, 4 = paired scoped shader translator (requires 2).
// Validity comes first, so 4, 5, negative and unknown profiles get nothing.
// A valid profile then gets each permission from its own bits: D24S8 from bit 1
// whatever the shader bits, scoped shaders from bits 2 and 4 together.
let private workerProfilePolicy (profile: int) : int =
    match profile with
    | 0 | 1 | 2 | 3 | 6 | 7 ->
        let depth = if (profile &&& 1) <> 0 then WORKER_POLICY_DEPTH24_STENCIL8 else 0
        let shaders = if (profile &&& 6) = 6 then WORKER_POLICY_SCOPED_SHADERS else 0
        WORKER_POLICY_VALID ||| depth ||| shaders
    | _ -> WORKER_POLICY_INVALID

let isValidWorkerProfile (profile: int) : bool =
    (workerProfilePolicy profile &&& WORKER_POLICY_VALID) <> 0

// True exactly for valid profiles with the paired scoped shader translator.
// Gates the advanced capset fields.
let supportsShaderProfile (profile: int) : bool =
    (workerProfilePolicy profile &&& WORKER_POLICY_SCOPED_SHADERS) <> 0

// Gates both the capset advertisement and delegated descriptor validation.
let supportsDepth24Stencil8 (profile: int) : bool =
    (workerProfilePolicy profile &&& WORKER_POLICY_DEPTH24_STENCIL8) <> 0

// Byte offsets in struct virgl_caps_v1
let private VIRGL_CAPS_MAX_VERSION = 0
let private VIRGL_CAPS_SAMPLER_FORMATS = 4
let private VIRGL_CAPS_RENDER_FORMATS = 68
let private VIRGL_CAPS_VERTEX_FORMATS = 196
let private VIRGL_CAPS_BSET = 260
let private VIRGL_CAPS_GLSL_LEVEL = 264
let private VIRGL_CAPS_MAX_TEXTURE_ARRAY_LAYERS = 268
let private VIRGL_CAPS_MAX_STREAMOUT_BUFFERS = 272
let private VIRGL_CAPS_MAX_RENDER_TARGETS = 280
let private VIRGL_CAPS_MAX_SAMPLES = 284
let private VIRGL_CAPS_PRIM_MASK = 288
let private VIRGL_CAPS_MAX_UNIFORM_BLOCKS = 296
let private VIRGL_CAPS_MAX_VIEWPORTS = 300

// Byte offsets in struct virgl_caps_v2, which begins with virgl_caps_v1
let private VIRGL_CAPS_POINT_LINE_FIRST = 308 // min_aliased_point_size
let private VIRGL_CAPS_POINT_LINE_LAST = 336 // max_smooth_line_width
let private VIRGL_CAPS_MAX_VERTEX_OUTPUTS = 352
let private VIRGL_CAPS_MAX_VERTEX_ATTRIBS = 356
let private VIRGL_CAPS_UNIFORM_BUFFER_OFFSET_ALIGNMENT = 384
let private VIRGL_CAPS_MAX_VERTEX_ATTRIB_STRIDE = 428
let private VIRGL_CAPS_MAX_TEXTURE_2D_SIZE = 484
let private VIRGL_CAPS_MAX_TEXTURE_3D_SIZE = 488
let private VIRGL_CAPS_MAX_TEXTURE_CUBE_SIZE = 492
let private VIRGL_CAPS_HOST_FEATURE_CHECK_VERSION = 556
let private VIRGL_CAPS_READBACK_FORMATS = 560
let private VIRGL_CAPS_RENDERER = 696
let private VIRGL_CAPS_RENDERER_SIZE = 64
let private VIRGL_CAPS_MAX_ANISOTROPY = 760
let private VIRGL_CAPS_MAX_TEXTURE_SAMPLERS = 764
let private VIRGL_CAPS_MAX_CONST_BUFFER_SIZE_VS = 832 // max_const_buffer_size[0]
let private VIRGL_CAPS_MAX_CONST_BUFFER_SIZE_FS = 836 // max_const_buffer_size[1]
let private VIRGL_CAPS_MAX_UNIFORM_BLOCK_SIZE = 1372

let private VIRGL_CAPS_VERTEX_R32G32B32A32_FLOAT = 31
let private VIRGL_CAPS_PRIM_TRIANGLES = 0x10u // 1 <<< PIPE_PRIM_TRIANGLES
let private VIRGL_CAPS_PRIM_ES3 = 0x7Fu // POINTS..TRIANGLE_FAN
// bset bits: start_instance(5) | primitive_restart(6) | blend_eq_sep(7) | instanceid(8)
//          | vertex_element_instance_divisor(9) | fragment_coord_conventions(15) | ubo(18)
let private VIRGL_CAPS_BSET_ES3 = 0x000483E0u
let private VIRGL_CAPS_FLOAT_ONE = 0x3F800000u

// Virgl3D command opcodes (matching virglrenderer/src/virgl_protocol.h & services/graphics/gpu_render_seam.fs)
let VIRGL_CCMD_NOP = 0
let VIRGL_CCMD_CREATE_OBJECT = 1
let VIRGL_CCMD_BIND_OBJECT = 2
let VIRGL_CCMD_DESTROY_OBJECT = 3
let VIRGL_CCMD_SET_VIEWPORT_STATE = 4
let VIRGL_CCMD_SET_FRAMEBUFFER_STATE = 5
let VIRGL_CCMD_SET_VERTEX_BUFFERS = 6
let VIRGL_CCMD_CLEAR = 7
let VIRGL_CCMD_DRAW_VBO = 8
let VIRGL_CCMD_RESOURCE_INLINE_WRITE = 9
let VIRGL_CCMD_SET_SAMPLER_VIEWS = 10
let VIRGL_CCMD_SET_INDEX_BUFFER = 11
let VIRGL_CCMD_SET_CONSTANT_BUFFER = 12
let VIRGL_CCMD_SET_STENCIL_REF = 13
let VIRGL_CCMD_SET_BLEND_COLOR = 14
let VIRGL_CCMD_SET_SCISSOR_STATE = 15
let VIRGL_CCMD_BLIT = 16
let VIRGL_CCMD_RESOURCE_COPY_REGION = 17
let VIRGL_CCMD_BIND_SAMPLER_STATES = 18
let VIRGL_CCMD_SET_UNIFORM_BUFFER = 27
let VIRGL_CCMD_BIND_SHADER = 31
let VIRGL_CCMD_SET_SHADER_BUFFERS = 34
let VIRGL_CCMD_LAUNCH_GRID = 37
let VIRGL_CCMD_END_TRANSFERS = 44

// Virgl3D object types
let VIRGL_OBJECT_NULL = 0
let VIRGL_OBJECT_BLEND = 1
let VIRGL_OBJECT_RASTERIZER = 2
let VIRGL_OBJECT_DSA = 3
let VIRGL_OBJECT_SHADER = 4
let VIRGL_OBJECT_VERTEX_ELEMENTS = 5
let VIRGL_OBJECT_SAMPLER_VIEW = 6
let VIRGL_OBJECT_SAMPLER_STATE = 7
let VIRGL_OBJECT_SURFACE = 8
let VIRGL_OBJECT_QUERY = 9
let VIRGL_OBJECT_STREAMOUT_TARGET = 10
let VIRGL_OBJECT_MSAA_SURFACE = 11
let VIRGL_OBJECT_MAX = 15

let VIRGL_MAX_COLOR_BUFS = 8
let VIRGL_MAX_VIEWPORTS = 16

// Clear buffer bitmask
let PIPE_CLEAR_DEPTH = 1u
let PIPE_CLEAR_STENCIL = 2u
let PIPE_CLEAR_COLOR0 = 4u
let PIPE_CLEAR_COLOR = 0x3FCu

// Blit S0 bit fields
let VIRGL_BLIT_S0_SCISSOR_ENABLE = 0x1000u

// Default quotas (maxDim and maxResources match services/virtualization/hv_gpu.fs)
let defaultMaxContexts = 16
let defaultMaxResources = 2048
let defaultMaxAttachmentsPerCtx = 2048
let defaultMaxObjectsPerCtx = 512
let defaultMaxDim = 4096
let defaultMaxDepth = 256
let defaultMaxArraySize = 256
let defaultMaxLevels = 13
let defaultMaxHostBytes = 768L * 1024L * 1024L
let defaultMaxCmdBufBytes = 256 * 1024
let defaultMaxBackingEntries = 16384
let private maxMsaaSamples = 16u
let private bytesPerPixel = 4

let private formatBpp (fmt: int) : int =
    if fmt = 64 || fmt = 74 || fmt = 177 || fmt = 181 then 1
    elif fmt = 16 || fmt = 65 || fmt = 75 || fmt = 91 || fmt = 178 || fmt = 182 || fmt = 185 || fmt = 189 then 2
    elif fmt = 1 || fmt = 2 || fmt = 3 || fmt = 4 || fmt = 8 || fmt = 18 || fmt = 20 || fmt = 21 || fmt = 28
         || fmt = 67 || fmt = 68 || fmt = 77 || fmt = 92 || fmt = 100 || fmt = 101 || fmt = 104 || fmt = 121
         || fmt = 124 || fmt = 125 || fmt = 131 || fmt = 134 || fmt = 180 || fmt = 184 || fmt = 186 || fmt = 190
         || fmt = 193 || fmt = 197 || fmt = 230 || fmt = 253 || fmt = 308 then 4
    elif fmt = 29 || fmt = 94 || fmt = 126 || fmt = 188 || fmt = 192 || fmt = 194 || fmt = 198 then 8
    elif fmt = 31 || fmt = 196 || fmt = 200 then 16
    else 0

let private elementBytes (target: int) (fmt: int) : int =
    if target = PIPE_BUFFER then 1
    else
        let b = formatBpp fmt
        if b > 0 then b else bytesPerPixel

// ============================================================================
// Pure little-endian codecs & buffer helpers
// ============================================================================

let private readU32Le (buf: byte[]) (off: int) : uint32 =
    let b0 = uint32 (int buf.[off] &&& 0xFF)
    let b1 = uint32 (int buf.[off + 1] &&& 0xFF)
    let b2 = uint32 (int buf.[off + 2] &&& 0xFF)
    let b3 = uint32 (int buf.[off + 3] &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private readU64Le (buf: byte[]) (off: int) : uint64 =
    let lo = uint64 (readU32Le buf off)
    let hi = uint64 (readU32Le buf (off + 4))
    lo ||| (hi <<< 32)

let private writeU32Le (dst: byte[]) (off: int) (v: uint32) : unit =
    dst.[off] <- byte (v &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private writeU64Le (dst: byte[]) (off: int) (v: uint64) : unit =
    writeU32Le dst off (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32Le dst (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFUL))

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    if len > 0 then Array.blit src srcOff dst dstOff len

let private readPixelU32 (buf: byte[]) (off: int) : uint32 = readU32Le buf off
let private writePixelU32 (buf: byte[]) (off: int) (v: uint32) : unit = writeU32Le buf off v

let private bytesToAsciiString (buf: byte[]) (off: int) (len: int) : string =
    let chars = Array.zeroCreate<char> len
    let mutable i = 0
    while i < len do
        chars.[i] <- char (int buf.[off + i] &&& 0xFF)
        i <- i + 1
    System.String(chars)

// ============================================================================
// Pixel format & IEEE-754 float32 conversion helpers (pure integer math)
// ============================================================================

// Depth/stencil formats (only delegated states with supportsDepth24Stencil8 can create).
// Their texels live in the worker alone: Pixels is empty and TotalBytes is charged.
let private isPrivateDepth (fmt: int) : bool =
    fmt = 16 || fmt = 18 || fmt = 20 || fmt = 21 || fmt = 126

let isFormatSupported (fmt: int) : bool =
    not (isPrivateDepth fmt) && formatBpp fmt > 0

// Convert raw IEEE-754 binary32 bits to clamped UNORM8 [0..255] without BCL calls.
let float32BitsToUnorm8 (bits: uint32) : byte =
    let sign = (bits >>> 31) &&& 1u
    let exp = int ((bits >>> 23) &&& 0xFFu)
    let frac = bits &&& 0x7FFFFFu
    if exp = 255 && frac <> 0u then 0uy
    elif sign <> 0u then 0uy
    elif exp >= 127 then 255uy
    elif exp < 118 then 0uy
    else
        let mant = uint64 (0x800000u ||| frac)
        let shift = 150 - exp
        let scaled = mant * 255UL
        let rounded = (scaled + (1UL <<< (shift - 1))) >>> shift
        if rounded > 255UL then 255uy else byte rounded

// Pack (r, g, b, a) into a little-endian uint32 matching services/virtualization/hv_gpu.fs vgPixel.
let packPixel (fmt: int) (r: byte) (g: byte) (b: byte) (a: byte) : uint32 =
    let ru = uint32 r
    let gu = uint32 g
    let bu = uint32 b
    let au = uint32 a
    if fmt = VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM then
        bu ||| (gu <<< 8) ||| (ru <<< 16) ||| (au <<< 24)
    elif fmt = VIRTIO_GPU_FORMAT_B8G8R8X8_UNORM then
        bu ||| (gu <<< 8) ||| (ru <<< 16) ||| 0xFF000000u
    elif fmt = VIRTIO_GPU_FORMAT_A8R8G8B8_UNORM then
        au ||| (ru <<< 8) ||| (gu <<< 16) ||| (bu <<< 24)
    elif fmt = VIRTIO_GPU_FORMAT_X8R8G8B8_UNORM then
        0xFFu ||| (ru <<< 8) ||| (gu <<< 16) ||| (bu <<< 24)
    elif fmt = VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM then
        ru ||| (gu <<< 8) ||| (bu <<< 16) ||| (au <<< 24)
    elif fmt = VIRTIO_GPU_FORMAT_X8B8G8R8_UNORM then
        0xFFu ||| (bu <<< 8) ||| (gu <<< 16) ||| (ru <<< 24)
    elif fmt = VIRTIO_GPU_FORMAT_A8B8G8R8_UNORM then
        au ||| (bu <<< 8) ||| (gu <<< 16) ||| (ru <<< 24)
    else
        // VIRTIO_GPU_FORMAT_R8G8B8X8_UNORM (134)
        ru ||| (gu <<< 8) ||| (bu <<< 16) ||| 0xFF000000u

let convertPixel (srcFmt: int) (dstFmt: int) (raw: uint32) : uint32 =
    if srcFmt = dstFmt then raw
    else
        let r, g, b, a =
            if srcFmt = VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM then
                byte ((raw >>> 16) &&& 0xFFu), byte ((raw >>> 8) &&& 0xFFu), byte (raw &&& 0xFFu), byte ((raw >>> 24) &&& 0xFFu)
            elif srcFmt = VIRTIO_GPU_FORMAT_B8G8R8X8_UNORM then
                byte ((raw >>> 16) &&& 0xFFu), byte ((raw >>> 8) &&& 0xFFu), byte (raw &&& 0xFFu), 0xFFuy
            elif srcFmt = VIRTIO_GPU_FORMAT_A8R8G8B8_UNORM then
                byte ((raw >>> 8) &&& 0xFFu), byte ((raw >>> 16) &&& 0xFFu), byte ((raw >>> 24) &&& 0xFFu), byte (raw &&& 0xFFu)
            elif srcFmt = VIRTIO_GPU_FORMAT_X8R8G8B8_UNORM then
                byte ((raw >>> 8) &&& 0xFFu), byte ((raw >>> 16) &&& 0xFFu), byte ((raw >>> 24) &&& 0xFFu), 0xFFuy
            elif srcFmt = VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM then
                byte (raw &&& 0xFFu), byte ((raw >>> 8) &&& 0xFFu), byte ((raw >>> 16) &&& 0xFFu), byte ((raw >>> 24) &&& 0xFFu)
            elif srcFmt = VIRTIO_GPU_FORMAT_X8B8G8R8_UNORM then
                byte ((raw >>> 24) &&& 0xFFu), byte ((raw >>> 16) &&& 0xFFu), byte ((raw >>> 8) &&& 0xFFu), 0xFFuy
            elif srcFmt = VIRTIO_GPU_FORMAT_A8B8G8R8_UNORM then
                byte ((raw >>> 24) &&& 0xFFu), byte ((raw >>> 16) &&& 0xFFu), byte ((raw >>> 8) &&& 0xFFu), byte (raw &&& 0xFFu)
            else
                byte (raw &&& 0xFFu), byte ((raw >>> 8) &&& 0xFFu), byte ((raw >>> 16) &&& 0xFFu), 0xFFuy
        packPixel dstFmt r g b a

// ============================================================================
// Wire types & codecs
// ============================================================================

type VirglCtrlHdr =
    { Type: uint32
      Flags: uint32
      FenceId: uint64
      CtxId: uint32
      RingIdx: byte }

type VirglBox =
    { X: uint32
      Y: uint32
      Z: uint32
      W: uint32
      H: uint32
      D: uint32 }

type VirglScissor =
    { MinX: int
      MinY: int
      MaxX: int
      MaxY: int }

type VirglViewport =
    { ScaleXBits: uint32
      ScaleYBits: uint32
      ScaleZBits: uint32
      TranslateXBits: uint32
      TranslateYBits: uint32
      TranslateZBits: uint32 }

type VirglCapsetInfo =
    { CapsetId: uint32
      MaxVersion: uint32
      MaxSize: uint32 }

// Guest memory access and device-wide usage lent for one processControl call.
// The engine never stores this record or any of its callbacks.
//   Check iova length: the whole range is DMA-accessible to the device.
//   Transfer toHost pixels walk: run walk with a visitor taking spans of
//     (guest IOVA, byte offset in pixels, length). walk is deterministic and
//     may be run twice, to check every span before any byte moves.
//   SharedResources/SharedBytes: 2D resources and host bytes that count
//     against the same device quotas.
type VirglDma =
    { Check: int64 -> int64 -> bool
      Transfer: bool -> byte[] -> ((int64 -> int -> int -> bool) -> bool) -> bool
      SharedResources: int
      SharedBytes: int64 }

type VirglLimits =
    { MaxContexts: int
      MaxResources: int
      MaxAttachmentsPerCtx: int
      MaxObjectsPerCtx: int
      MaxWidth: int
      MaxHeight: int
      MaxDepth: int
      MaxArraySize: int
      MaxLevels: int
      MaxHostBytes: int64
      MaxCmdBufBytes: int }

let defaultLimits : VirglLimits =
    { MaxContexts = defaultMaxContexts
      MaxResources = defaultMaxResources
      MaxAttachmentsPerCtx = defaultMaxAttachmentsPerCtx
      MaxObjectsPerCtx = defaultMaxObjectsPerCtx
      MaxWidth = defaultMaxDim
      MaxHeight = defaultMaxDim
      MaxDepth = defaultMaxDepth
      MaxArraySize = defaultMaxArraySize
      MaxLevels = defaultMaxLevels
      MaxHostBytes = defaultMaxHostBytes
      MaxCmdBufBytes = defaultMaxCmdBufBytes }

let encodeCtrlHdr (h: VirglCtrlHdr) (dst: byte[]) (off: int) : bool =
    if off < 0 || dst.Length - off < VIRTIO_GPU_HDR_SIZE then false
    else
        writeU32Le dst off h.Type
        writeU32Le dst (off + 4) h.Flags
        writeU64Le dst (off + 8) h.FenceId
        writeU32Le dst (off + 16) h.CtxId
        dst.[off + 20] <- h.RingIdx
        dst.[off + 21] <- 0uy
        dst.[off + 22] <- 0uy
        dst.[off + 23] <- 0uy
        true

let decodeCtrlHdr (src: byte[]) (off: int) : VirglCtrlHdr option =
    if off < 0 || src.Length - off < VIRTIO_GPU_HDR_SIZE then None
    else
        Some
            { Type = readU32Le src off
              Flags = readU32Le src (off + 4)
              FenceId = readU64Le src (off + 8)
              CtxId = readU32Le src (off + 16)
              RingIdx = src.[off + 20] }

let virglCmd0 (lenWords: int) (objType: int) (ccmd: int) : uint32 =
    ((uint32 lenWords &&& 0xFFFFu) <<< 16)
    ||| ((uint32 objType &&& 0xFFu) <<< 8)
    ||| (uint32 ccmd &&& 0xFFu)

let private makeRespHdr (req: VirglCtrlHdr) (rc: int) (payloadLen: int) : byte[] =
    let out = Array.zeroCreate<byte> (VIRTIO_GPU_HDR_SIZE + payloadLen)
    let flags = req.Flags &&& VIRTIO_GPU_FLAG_FENCE
    let fence = if flags <> 0u then req.FenceId else 0UL
    writeU32Le out 0 (uint32 rc)
    writeU32Le out 4 flags
    writeU64Le out 8 fence
    writeU32Le out 16 0u
    writeU32Le out 20 0u
    out

let private encodeHeaderOnly (cmdType: int) (ctxId: uint32) (fenceId: uint64) (totalLen: int) : byte[] =
    let buf = Array.zeroCreate<byte> totalLen
    let flags = if fenceId <> 0UL then VIRTIO_GPU_FLAG_FENCE else 0u
    let h =
        { Type = uint32 cmdType
          Flags = flags
          FenceId = fenceId
          CtxId = ctxId
          RingIdx = 0uy }
    let _ = encodeCtrlHdr h buf 0
    buf

let encodeGetCapsetInfo (capsetIndex: uint32) (fenceId: uint64) : byte[] =
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_GET_CAPSET_INFO 0u fenceId VIRTIO_GPU_GET_CAPSET_INFO_SIZE
    writeU32Le buf 24 capsetIndex
    buf

let encodeGetCapset (capsetId: uint32) (capsetVersion: uint32) (fenceId: uint64) : byte[] =
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_GET_CAPSET 0u fenceId VIRTIO_GPU_GET_CAPSET_SIZE
    writeU32Le buf 24 capsetId
    writeU32Le buf 28 capsetVersion
    buf

let encodeCtxCreate (ctxId: uint32) (contextInit: uint32) (debugName: string) (fenceId: uint64) : byte[] =
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_CTX_CREATE ctxId fenceId VIRTIO_GPU_CTX_CREATE_SIZE
    let rawLen = debugName.Length
    let nlen = if rawLen > VIRTIO_GPU_MAX_DEBUG_NAME then VIRTIO_GPU_MAX_DEBUG_NAME else rawLen
    writeU32Le buf 24 (uint32 nlen)
    writeU32Le buf 28 contextInit
    let mutable i = 0
    while i < nlen do
        buf.[32 + i] <- byte (int debugName.[i] &&& 0xFF)
        i <- i + 1
    buf

let encodeCtxDestroy (ctxId: uint32) (fenceId: uint64) : byte[] =
    encodeHeaderOnly VIRTIO_GPU_CMD_CTX_DESTROY ctxId fenceId VIRTIO_GPU_CTX_DESTROY_SIZE

let encodeCtxAttachResource (ctxId: uint32) (resourceId: uint32) (fenceId: uint64) : byte[] =
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_CTX_ATTACH_RESOURCE ctxId fenceId VIRTIO_GPU_CTX_RESOURCE_SIZE
    writeU32Le buf 24 resourceId
    buf

let encodeCtxDetachResource (ctxId: uint32) (resourceId: uint32) (fenceId: uint64) : byte[] =
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_CTX_DETACH_RESOURCE ctxId fenceId VIRTIO_GPU_CTX_RESOURCE_SIZE
    writeU32Le buf 24 resourceId
    buf

let encodeResourceCreate3D
    (resourceId: uint32)
    (target: uint32)
    (format: uint32)
    (bind: uint32)
    (width: uint32)
    (height: uint32)
    (depth: uint32)
    (arraySize: uint32)
    (lastLevel: uint32)
    (nrSamples: uint32)
    (flags: uint32)
    (fenceId: uint64)
    : byte[] =
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_RESOURCE_CREATE_3D 0u fenceId VIRTIO_GPU_RESOURCE_CREATE_3D_SIZE
    writeU32Le buf 24 resourceId
    writeU32Le buf 28 target
    writeU32Le buf 32 format
    writeU32Le buf 36 bind
    writeU32Le buf 40 width
    writeU32Le buf 44 height
    writeU32Le buf 48 depth
    writeU32Le buf 52 arraySize
    writeU32Le buf 56 lastLevel
    writeU32Le buf 60 nrSamples
    writeU32Le buf 64 flags
    buf

let encodeResourceUnref (resourceId: uint32) (fenceId: uint64) : byte[] =
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_RESOURCE_UNREF 0u fenceId VIRTIO_GPU_RESOURCE_UNREF_SIZE
    writeU32Le buf 24 resourceId
    buf

// pairs is flattened: guest IOVA, byte length, guest IOVA, byte length, ...
let encodeResourceAttachBacking (resourceId: uint32) (pairs: int64[]) (fenceId: uint64) : byte[] =
    let count = pairs.Length / 2
    let buf =
        encodeHeaderOnly
            VIRTIO_GPU_CMD_RESOURCE_ATTACH_BACKING
            0u
            fenceId
            (VIRTIO_GPU_ATTACH_BACKING_HDR_SIZE + count * VIRTIO_GPU_MEM_ENTRY_SIZE)
    writeU32Le buf 24 resourceId
    writeU32Le buf 28 (uint32 count)
    let mutable i = 0
    while i < count do
        let at = VIRTIO_GPU_ATTACH_BACKING_HDR_SIZE + i * VIRTIO_GPU_MEM_ENTRY_SIZE
        writeU64Le buf at (uint64 pairs.[i * 2])
        writeU32Le buf (at + 8) (uint32 pairs.[i * 2 + 1])
        i <- i + 1
    buf

let encodeResourceDetachBacking (resourceId: uint32) (fenceId: uint64) : byte[] =
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_RESOURCE_DETACH_BACKING 0u fenceId VIRTIO_GPU_DETACH_BACKING_SIZE
    writeU32Le buf 24 resourceId
    buf

let encodeTransfer3D
    (cmdType: int)
    (ctxId: uint32)
    (box: VirglBox)
    (offset: uint64)
    (resourceId: uint32)
    (level: uint32)
    (stride: uint32)
    (layerStride: uint32)
    (fenceId: uint64)
    : byte[] =
    let buf = encodeHeaderOnly cmdType ctxId fenceId VIRTIO_GPU_TRANSFER_3D_SIZE
    writeU32Le buf 24 box.X
    writeU32Le buf 28 box.Y
    writeU32Le buf 32 box.Z
    writeU32Le buf 36 box.W
    writeU32Le buf 40 box.H
    writeU32Le buf 44 box.D
    writeU64Le buf 48 offset
    writeU32Le buf 56 resourceId
    writeU32Le buf 60 level
    writeU32Le buf 64 stride
    writeU32Le buf 68 layerStride
    buf

let encodeSubmit3D (ctxId: uint32) (words: uint32[]) (fenceId: uint64) : byte[] =
    let byteLen = words.Length * 4
    let buf = encodeHeaderOnly VIRTIO_GPU_CMD_SUBMIT_3D ctxId fenceId (VIRTIO_GPU_SUBMIT_3D_HDR_SIZE + byteLen)
    writeU32Le buf 24 (uint32 byteLen)
    writeU32Le buf 28 0u
    let mutable i = 0
    while i < words.Length do
        writeU32Le buf (VIRTIO_GPU_SUBMIT_3D_HDR_SIZE + i * 4) words.[i]
        i <- i + 1
    buf

// ============================================================================
// Capset payload encoding: struct virgl_caps_v1 and virgl_caps_v2 from
// src/virtio/virtio-gpu/virgl_hw.h, Mesa 25.2.8 and 26.0.8. virglrenderer 1.0
// has the same v2 layout without the six trailing max_shader_storage_blocks.
//
// The values describe the supported workload subset, not full GL: triangle
// lists with ES2-era shaders, one 8-bit color target and one 2D texture.
// Worker profiles with scoped shaders add inline vertex and fragment constants
// and eight textures per stage. User uniform buffers are never supported.
// Every field left zero is unsupported or unspecified.
// ============================================================================

let private setCapsFormat (buf: byte[]) (maskOff: int) (format: int) : unit =
    let at = maskOff + (format >>> 5) * 4
    writeU32Le buf at (readU32Le buf at ||| (1u <<< (format &&& 31)))

let private setCapsColorFormats (buf: byte[]) (maskOff: int) : unit =
    setCapsFormat buf maskOff VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM
    setCapsFormat buf maskOff VIRTIO_GPU_FORMAT_B8G8R8X8_UNORM
    setCapsFormat buf maskOff VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM
    setCapsFormat buf maskOff VIRTIO_GPU_FORMAT_R8G8B8X8_UNORM

let private setCapsEs3SamplerFormats (buf: byte[]) (maskOff: int) : unit =
    setCapsColorFormats buf maskOff
    // sRGB
    setCapsFormat buf maskOff 100 // B8G8R8A8_SRGB
    setCapsFormat buf maskOff 101 // B8G8R8X8_SRGB
    setCapsFormat buf maskOff 104 // R8G8B8A8_SRGB
    setCapsFormat buf maskOff 230 // R8G8B8X8_SRGB
    // R/RG unorm & snorm
    setCapsFormat buf maskOff 64  // R8_UNORM
    setCapsFormat buf maskOff 65  // R8G8_UNORM
    setCapsFormat buf maskOff 74  // R8_SNORM
    setCapsFormat buf maskOff 75  // R8G8_SNORM
    setCapsFormat buf maskOff 77  // R8G8B8A8_SNORM
    // 10-10-10-2 & packed float & shared exponent
    setCapsFormat buf maskOff 8   // R10G10B10A2_UNORM
    setCapsFormat buf maskOff 131 // B10G10R10A2_UNORM
    setCapsFormat buf maskOff 253 // R10G10B10A2_UINT
    setCapsFormat buf maskOff 308 // R10G10B10X2_UNORM
    setCapsFormat buf maskOff 124 // R11G11B10_FLOAT
    setCapsFormat buf maskOff 125 // R9G9B9E5_FLOAT
    // Half-float & float
    setCapsFormat buf maskOff 91  // R16_FLOAT
    setCapsFormat buf maskOff 92  // R16G16_FLOAT
    setCapsFormat buf maskOff 94  // R16G16B16A16_FLOAT
    setCapsFormat buf maskOff 28  // R32_FLOAT
    setCapsFormat buf maskOff 29  // R32G32_FLOAT
    setCapsFormat buf maskOff 31  // R32G32B32A32_FLOAT
    // Integer textures
    setCapsFormat buf maskOff 177 // R8_UINT
    setCapsFormat buf maskOff 178 // R8G8_UINT
    setCapsFormat buf maskOff 180 // R8G8B8A8_UINT
    setCapsFormat buf maskOff 181 // R8_SINT
    setCapsFormat buf maskOff 182 // R8G8_SINT
    setCapsFormat buf maskOff 184 // R8G8B8A8_SINT
    setCapsFormat buf maskOff 185 // R16_UINT
    setCapsFormat buf maskOff 186 // R16G16_UINT
    setCapsFormat buf maskOff 188 // R16G16B16A16_UINT
    setCapsFormat buf maskOff 189 // R16_SINT
    setCapsFormat buf maskOff 190 // R16G16_SINT
    setCapsFormat buf maskOff 192 // R16G16B16A16_SINT
    setCapsFormat buf maskOff 193 // R32_UINT
    setCapsFormat buf maskOff 194 // R32G32_UINT
    setCapsFormat buf maskOff 196 // R32G32B32A32_UINT
    setCapsFormat buf maskOff 197 // R32_SINT
    setCapsFormat buf maskOff 198 // R32G32_SINT
    setCapsFormat buf maskOff 200 // R32G32B32A32_SINT

let private setCapsEs3RenderFormats (buf: byte[]) (maskOff: int) : unit =
    setCapsColorFormats buf maskOff
    setCapsFormat buf maskOff 100
    setCapsFormat buf maskOff 101
    setCapsFormat buf maskOff 104
    setCapsFormat buf maskOff 230
    setCapsFormat buf maskOff 64
    setCapsFormat buf maskOff 65
    setCapsFormat buf maskOff 8
    setCapsFormat buf maskOff 131
    setCapsFormat buf maskOff 253
    setCapsFormat buf maskOff 308
    setCapsFormat buf maskOff 124
    setCapsFormat buf maskOff 91
    setCapsFormat buf maskOff 92
    setCapsFormat buf maskOff 94
    setCapsFormat buf maskOff 28
    setCapsFormat buf maskOff 29
    setCapsFormat buf maskOff 31
    setCapsFormat buf maskOff 177
    setCapsFormat buf maskOff 178
    setCapsFormat buf maskOff 180
    setCapsFormat buf maskOff 181
    setCapsFormat buf maskOff 182
    setCapsFormat buf maskOff 184
    setCapsFormat buf maskOff 185
    setCapsFormat buf maskOff 186
    setCapsFormat buf maskOff 188
    setCapsFormat buf maskOff 189
    setCapsFormat buf maskOff 190
    setCapsFormat buf maskOff 192
    setCapsFormat buf maskOff 193
    setCapsFormat buf maskOff 194
    setCapsFormat buf maskOff 196
    setCapsFormat buf maskOff 197
    setCapsFormat buf maskOff 198
    setCapsFormat buf maskOff 200

let private setCapsEs3VertexFormats (buf: byte[]) (maskOff: int) : unit =
    // Float32 1..4
    setCapsFormat buf maskOff 28
    setCapsFormat buf maskOff 29
    setCapsFormat buf maskOff 30
    setCapsFormat buf maskOff 31
    // Half-float 1..4 (ARB_half_float_vertex required for ES 3.0)
    setCapsFormat buf maskOff 91
    setCapsFormat buf maskOff 92
    setCapsFormat buf maskOff 93
    setCapsFormat buf maskOff 94
    // 16-bit unorm/uscaled/snorm/sscaled
    setCapsFormat buf maskOff 49
    setCapsFormat buf maskOff 51
    setCapsFormat buf maskOff 53
    setCapsFormat buf maskOff 55
    setCapsFormat buf maskOff 57
    setCapsFormat buf maskOff 59
    setCapsFormat buf maskOff 61
    setCapsFormat buf maskOff 63
    // 8-bit unorm/uscaled/snorm/sscaled
    setCapsFormat buf maskOff 67
    setCapsFormat buf maskOff 71
    setCapsFormat buf maskOff 72
    setCapsFormat buf maskOff 75
    setCapsFormat buf maskOff 77
    setCapsFormat buf maskOff 79
    setCapsFormat buf maskOff 85
    // 32-bit uint/int 1..4
    setCapsFormat buf maskOff 193
    setCapsFormat buf maskOff 194
    setCapsFormat buf maskOff 195
    setCapsFormat buf maskOff 196
    setCapsFormat buf maskOff 197
    setCapsFormat buf maskOff 198
    setCapsFormat buf maskOff 199
    setCapsFormat buf maskOff 200

let private writeCapsV1 (profile: int) (buf: byte[]) (capsetId: int) : unit =
    writeU32Le buf VIRGL_CAPS_MAX_VERSION (uint32 capsetId)
    let isEs3 = supportsShaderProfile profile
    if isEs3 then
        setCapsEs3SamplerFormats buf VIRGL_CAPS_SAMPLER_FORMATS
        setCapsEs3RenderFormats buf VIRGL_CAPS_RENDER_FORMATS
        setCapsEs3VertexFormats buf VIRGL_CAPS_VERTEX_FORMATS
    else
        setCapsColorFormats buf VIRGL_CAPS_SAMPLER_FORMATS
        setCapsColorFormats buf VIRGL_CAPS_RENDER_FORMATS
        setCapsFormat buf VIRGL_CAPS_VERTEX_FORMATS VIRGL_CAPS_VERTEX_R32G32B32A32_FLOAT
        setCapsFormat buf VIRGL_CAPS_VERTEX_FORMATS VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM
    // Mesa's virgl_is_format_supported checks the sampler mask for
    // PIPE_BIND_DEPTH_STENCIL too, not the depthstencil field, which native
    // libvirglrenderer also leaves zero.
    if supportsDepth24Stencil8 profile then
        setCapsFormat buf VIRGL_CAPS_SAMPLER_FORMATS 20 // S8_UINT_Z24_UNORM
        if isEs3 then
            setCapsFormat buf VIRGL_CAPS_SAMPLER_FORMATS 16  // Z16_UNORM
            setCapsFormat buf VIRGL_CAPS_SAMPLER_FORMATS 18  // Z32_FLOAT
            setCapsFormat buf VIRGL_CAPS_SAMPLER_FORMATS 21  // Z24X8_UNORM
            setCapsFormat buf VIRGL_CAPS_SAMPLER_FORMATS 126 // Z32_FLOAT_S8X24_UINT
    if isEs3 then
        writeU32Le buf VIRGL_CAPS_BSET VIRGL_CAPS_BSET_ES3
        writeU32Le buf VIRGL_CAPS_GLSL_LEVEL 330u
        writeU32Le buf VIRGL_CAPS_MAX_TEXTURE_ARRAY_LAYERS 256u
        writeU32Le buf VIRGL_CAPS_MAX_STREAMOUT_BUFFERS 4u
        writeU32Le buf VIRGL_CAPS_MAX_RENDER_TARGETS 4u
        writeU32Le buf VIRGL_CAPS_MAX_SAMPLES 1u // fake_sw_msaa -> ES 3.0 advertises 4x safely
        writeU32Le buf VIRGL_CAPS_PRIM_MASK VIRGL_CAPS_PRIM_ES3
        writeU32Le buf VIRGL_CAPS_MAX_UNIFORM_BLOCKS 14u
    else
        writeU32Le buf VIRGL_CAPS_GLSL_LEVEL 120u // minimum desktop profile
        writeU32Le buf VIRGL_CAPS_MAX_RENDER_TARGETS 1u
        writeU32Le buf VIRGL_CAPS_MAX_SAMPLES 1u
        writeU32Le buf VIRGL_CAPS_PRIM_MASK (VIRGL_CAPS_PRIM_TRIANGLES ||| 0x03u)
    writeU32Le buf VIRGL_CAPS_MAX_VIEWPORTS 1u

let private writeCapsV2Extension (profile: int) (buf: byte[]) : unit =
    let isEs3 = supportsShaderProfile profile
    let mutable at = VIRGL_CAPS_POINT_LINE_FIRST
    while at <= VIRGL_CAPS_POINT_LINE_LAST do
        writeU32Le buf at VIRGL_CAPS_FLOAT_ONE
        at <- at + 4
    writeU32Le buf VIRGL_CAPS_MAX_VERTEX_OUTPUTS 16u
    writeU32Le buf VIRGL_CAPS_MAX_VERTEX_ATTRIBS 16u
    writeU32Le buf VIRGL_CAPS_UNIFORM_BUFFER_OFFSET_ALIGNMENT (if isEs3 then 256u else 16u)
    writeU32Le buf VIRGL_CAPS_MAX_VERTEX_ATTRIB_STRIDE 2048u
    writeU32Le buf VIRGL_CAPS_MAX_TEXTURE_2D_SIZE (if isEs3 then 2048u else 1024u)
    if isEs3 then
        writeU32Le buf VIRGL_CAPS_MAX_TEXTURE_3D_SIZE 256u
        writeU32Le buf VIRGL_CAPS_MAX_TEXTURE_CUBE_SIZE 2048u
    writeU32Le buf VIRGL_CAPS_HOST_FEATURE_CHECK_VERSION 15u // avoids implicit timer query
    if isEs3 then setCapsEs3RenderFormats buf VIRGL_CAPS_READBACK_FORMATS
    else setCapsColorFormats buf VIRGL_CAPS_READBACK_FORMATS
    let renderer = "RBT Render/1"
    let mutable i = 0
    while i < renderer.Length && i < VIRGL_CAPS_RENDERER_SIZE - 1 do
        buf.[VIRGL_CAPS_RENDERER + i] <- byte (int renderer.[i] &&& 0xFF)
        i <- i + 1
    writeU32Le buf VIRGL_CAPS_MAX_ANISOTROPY VIRGL_CAPS_FLOAT_ONE
    if isEs3 then
        writeU32Le buf VIRGL_CAPS_MAX_TEXTURE_SAMPLERS 8u // simultaneous, per stage
        writeU32Le buf VIRGL_CAPS_MAX_CONST_BUFFER_SIZE_VS 16384u
        writeU32Le buf VIRGL_CAPS_MAX_CONST_BUFFER_SIZE_FS 16384u
        writeU32Le buf VIRGL_CAPS_MAX_UNIFORM_BLOCK_SIZE 16384u
    else
        writeU32Le buf VIRGL_CAPS_MAX_TEXTURE_SAMPLERS 1u

let capsetInfoAt (index: uint32) : VirglCapsetInfo option =
    if index = 0u then
        Some
            { CapsetId = uint32 VIRTIO_GPU_CAPSET_VIRGL
              MaxVersion = uint32 VIRTIO_GPU_CAPSET_VIRGL_VERSION
              MaxSize = uint32 VIRTIO_GPU_CAPSET_VIRGL_SIZE }
    elif index = 1u then
        Some
            { CapsetId = uint32 VIRTIO_GPU_CAPSET_VIRGL2
              MaxVersion = uint32 VIRTIO_GPU_CAPSET_VIRGL2_VERSION
              MaxSize = uint32 VIRTIO_GPU_CAPSET_VIRGL2_SIZE }
    else None

// The id alone selects the struct. Mesa's DRM winsys leaves cap_set_ver zero.
// An invalid worker profile gets no payload, never the baseline.
let capsetPayload (profile: int) (capsetId: uint32) (version: uint32) : byte[] option =
    if not (isValidWorkerProfile profile) then None
    elif capsetId = uint32 VIRTIO_GPU_CAPSET_VIRGL && version <= uint32 VIRTIO_GPU_CAPSET_VIRGL_VERSION then
        let buf = Array.zeroCreate<byte> VIRTIO_GPU_CAPSET_VIRGL_SIZE
        writeCapsV1 profile buf VIRTIO_GPU_CAPSET_VIRGL
        Some buf
    elif capsetId = uint32 VIRTIO_GPU_CAPSET_VIRGL2 && version <= uint32 VIRTIO_GPU_CAPSET_VIRGL2_VERSION then
        let buf = Array.zeroCreate<byte> VIRTIO_GPU_CAPSET_VIRGL2_SIZE
        writeCapsV1 profile buf VIRTIO_GPU_CAPSET_VIRGL2
        writeCapsV2Extension profile buf
        Some buf
    else None

// ============================================================================
// Internal resource, object, context & engine state
// ============================================================================

type VirglResource =
    { mutable InUse: bool
      mutable Id: uint32
      mutable Target: int
      mutable Format: int
      mutable Bind: uint32
      mutable Width: int
      mutable Height: int
      mutable Depth: int
      mutable ArraySize: int
      mutable LastLevel: int
      mutable NrSamples: uint32
      mutable Flags: uint32
      mutable TotalBytes: int64
      mutable Pixels: byte[]
      // Owned (guest IOVA, length) pairs; empty when no backing is attached.
      mutable Backing: int64[]
      mutable BackingBytes: int64
      // Delegated mode only. Gen names the latest attachment; 0 means never
      // attached, so Pixels are still initial (zero, but 255 in unused X bytes).
      // Dirty: the worker holds newer pixels.
      mutable Gen: uint32
      mutable Dirty: bool
      mutable Rendered: bool
      mutable Lease: uint32
      // Monotonic sequence stamped at SUBMIT_3D render time (NOT VGW_PRESENT time)
      // so out-of-order commits of newly rendered swapchain slots never jump backwards.
      mutable RenderSeq: uint32
      // Delegated mode only: worker context still holding a deferred last-user detach
      // so CTX_DETACH_RESOURCE followed by RESOURCE_UNREF avoids a bogus GPU readback.
      mutable DeferredDetachCtx: uint32 }

type VirglObject =
    { mutable InUse: bool
      mutable Handle: uint32
      mutable ObjType: int
      mutable ResId: uint32
      mutable Format: int
      mutable Level: int
      mutable FirstLayer: int
      mutable LastLayer: int }

type VirglContext =
    { mutable InUse: bool
      mutable CtxId: uint32
      // Delegated mode only: the worker's name for this context, never the guest's.
      mutable WorkerCtx: uint32
      mutable ContextInit: uint32
      mutable DebugName: string
      Attached: uint32[]
      Objects: VirglObject[]
      BoundObjects: uint32[]
      CbufHandles: uint32[]
      mutable NrCbufs: int
      mutable ZsbufHandle: uint32
      mutable HasScissor: bool
      Scissors: VirglScissor[]
      Viewports: VirglViewport[]
      mutable EndTransfersCount: int }

// One private worker which executes the 3D stream. Epoch, Seq, NextCtx and
// NextGen are the next values to use; 0 means exhausted. An epoch lasts until its
// last context closes. All its contexts share Seq, and none of their names is
// reused in it. Generations are never reused at all. Retired is final. Profile is
// what the worker was admitted with, and never changes.
type VirglDelegate =
    { Exchange: byte[] -> byte[] option
      Revoke: unit -> unit
      Profile: int
      mutable Epoch: uint32
      mutable Seq: uint32
      mutable NextCtx: uint32
      mutable NextGen: uint32
      mutable Busy: bool
      mutable Retired: bool }

type VirglState =
    { Delegate: VirglDelegate option // None: the local engine
      Limits: VirglLimits
      Contexts: VirglContext[]
      Resources: VirglResource[]
      mutable ActiveContexts: int
      mutable ActiveResources: int
      mutable HostBytes: int64
      mutable NextRenderSeq: uint32 }

let private emptyResource () : VirglResource =
    { InUse = false
      Id = 0u
      Target = 0
      Format = 0
      Bind = 0u
      Width = 0
      Height = 0
      Depth = 0
      ArraySize = 0
      LastLevel = 0
      NrSamples = 0u
      Flags = 0u
      TotalBytes = 0L
      Pixels = Array.zeroCreate<byte> 0
      Backing = Array.zeroCreate<int64> 0
      BackingBytes = 0L
      Gen = 0u
      Dirty = false
      Rendered = false
      Lease = 0u
      RenderSeq = 0u
      DeferredDetachCtx = 0u }

let private emptyObject () : VirglObject =
    { InUse = false
      Handle = 0u
      ObjType = 0
      ResId = 0u
      Format = 0
      Level = 0
      FirstLayer = 0
      LastLayer = 0 }

let private emptyScissor () : VirglScissor =
    { MinX = 0; MinY = 0; MaxX = 0; MaxY = 0 }

let private emptyViewport () : VirglViewport =
    { ScaleXBits = 0u
      ScaleYBits = 0u
      ScaleZBits = 0u
      TranslateXBits = 0u
      TranslateYBits = 0u
      TranslateZBits = 0u }

let private emptyContext (limits: VirglLimits) : VirglContext =
    let objs = Array.zeroCreate<VirglObject> limits.MaxObjectsPerCtx
    let mutable i = 0
    while i < objs.Length do
        objs.[i] <- emptyObject ()
        i <- i + 1
    let scissors = Array.zeroCreate<VirglScissor> VIRGL_MAX_VIEWPORTS
    let viewports = Array.zeroCreate<VirglViewport> VIRGL_MAX_VIEWPORTS
    let mutable j = 0
    while j < VIRGL_MAX_VIEWPORTS do
        scissors.[j] <- emptyScissor ()
        viewports.[j] <- emptyViewport ()
        j <- j + 1
    { InUse = false
      CtxId = 0u
      WorkerCtx = 0u
      ContextInit = 0u
      DebugName = ""
      Attached = Array.zeroCreate<uint32> limits.MaxAttachmentsPerCtx
      Objects = objs
      BoundObjects = Array.zeroCreate<uint32> (VIRGL_OBJECT_MAX + 1)
      CbufHandles = Array.zeroCreate<uint32> VIRGL_MAX_COLOR_BUFS
      NrCbufs = 0
      ZsbufHandle = 0u
      HasScissor = false
      Scissors = scissors
      Viewports = viewports
      EndTransfersCount = 0 }

let createStateWithLimits (limits: VirglLimits) : VirglState =
    let ctxs = Array.zeroCreate<VirglContext> limits.MaxContexts
    let mutable i = 0
    while i < ctxs.Length do
        ctxs.[i] <- emptyContext limits
        i <- i + 1
    let res = Array.zeroCreate<VirglResource> limits.MaxResources
    let mutable j = 0
    while j < res.Length do
        res.[j] <- emptyResource ()
        j <- j + 1
    { Delegate = None
      Limits = limits
      Contexts = ctxs
      Resources = res
      ActiveContexts = 0
      ActiveResources = 0
      HostBytes = 0L
      NextRenderSeq = 0u }

let createState () : VirglState = createStateWithLimits defaultLimits

// ============================================================================
// Lookup & geometry helpers (overflow-safe 64-bit math)
// ============================================================================

let private findCtxIdx (s: VirglState) (ctxId: uint32) : int =
    if ctxId = 0u then -1
    else
        let mutable i = 0
        let mutable found = -1
        while i < s.Contexts.Length && found < 0 do
            let c = s.Contexts.[i]
            if c.InUse && c.CtxId = ctxId then found <- i
            i <- i + 1
        found

let private findFreeCtxIdx (s: VirglState) : int =
    let mutable i = 0
    let mutable found = -1
    while i < s.Contexts.Length && found < 0 do
        if not s.Contexts.[i].InUse then found <- i
        i <- i + 1
    found

let private findResIdx (s: VirglState) (resId: uint32) : int =
    if resId = 0u then -1
    else
        let mutable i = 0
        let mutable found = -1
        while i < s.Resources.Length && found < 0 do
            let r = s.Resources.[i]
            if r.InUse && r.Id = resId then found <- i
            i <- i + 1
        found

let private findFreeResIdx (s: VirglState) : int =
    let mutable i = 0
    let mutable found = -1
    while i < s.Resources.Length && found < 0 do
        if not s.Resources.[i].InUse then found <- i
        i <- i + 1
    found

let private findAttachSlot (c: VirglContext) (resId: uint32) : int =
    let mutable i = 0
    let mutable found = -1
    while i < c.Attached.Length && found < 0 do
        if c.Attached.[i] = resId then found <- i
        i <- i + 1
    found

// A live context other than slot except which has the known resource attached, or -1.
let private findUserIdx (s: VirglState) (except: int) (resId: uint32) : int =
    let mutable i = 0
    let mutable found = -1
    while i < s.Contexts.Length && found < 0 do
        let c = s.Contexts.[i]
        if i <> except && c.InUse && findAttachSlot c resId >= 0 then found <- i
        i <- i + 1
    found

let private isOnlyUser (s: VirglState) (ci: int) (r: VirglResource) : bool =
    r.InUse && findAttachSlot s.Contexts.[ci] r.Id >= 0 && findUserIdx s ci r.Id < 0

let private findObjIdx (c: VirglContext) (handle: uint32) : int =
    if handle = 0u then -1
    else
        let mutable i = 0
        let mutable found = -1
        while i < c.Objects.Length && found < 0 do
            let o = c.Objects.[i]
            if o.InUse && o.Handle = handle then found <- i
            i <- i + 1
        found

let private findFreeObjIdx (c: VirglContext) : int =
    let mutable i = 0
    let mutable found = -1
    while i < c.Objects.Length && found < 0 do
        if not c.Objects.[i].InUse then found <- i
        i <- i + 1
    found

let private isArrayTarget (target: int) : bool =
    target = PIPE_TEXTURE_1D_ARRAY
    || target = PIPE_TEXTURE_2D_ARRAY
    || target = PIPE_TEXTURE_CUBE
    || target = PIPE_TEXTURE_CUBE_ARRAY

let private mipDim (baseDim: int) (level: int) : int =
    let shifted = baseDim >>> level
    if shifted < 1 then 1 else shifted

let private levelDims (r: VirglResource) (level: int) : int * int * int =
    let lw = mipDim r.Width level
    let lh = mipDim r.Height level
    let lz = if isArrayTarget r.Target then r.ArraySize else mipDim r.Depth level
    lw, lh, lz

// Overflow-safe total byte count for all mip levels and slices. Returns -1L on overflow/quota exceed.
let private computeResourceBytes
    (limit: int64)
    (target: int)
    (format: int)
    (w: int)
    (h: int)
    (d: int)
    (arraySize: int)
    (lastLevel: int)
    : int64 =
    let isArr = isArrayTarget target
    let unitBytes = int64 (elementBytes target format)
    let mutable total = 0L
    let mutable lvl = 0
    let mutable ok = true
    while lvl <= lastLevel && ok do
        let lw = int64 (mipDim w lvl)
        let lh = int64 (mipDim h lvl)
        let lz = if isArr then int64 arraySize else int64 (mipDim d lvl)
        if lw > limit / unitBytes then ok <- false
        else
            let rowBytes = lw * unitBytes
            if lh > limit / rowBytes then ok <- false
            else
                let sliceBytes = rowBytes * lh
                if lz > limit / sliceBytes then ok <- false
                else
                    let lvlBytes = sliceBytes * lz
                    if lvlBytes > limit - total then ok <- false
                    else total <- total + lvlBytes
        lvl <- lvl + 1
    if ok then total else -1L

let private levelByteOffset (r: VirglResource) (level: int) : int64 =
    let isArr = isArrayTarget r.Target
    let bpp = int64 (elementBytes r.Target r.Format)
    let mutable off = 0L
    let mutable lvl = 0
    while lvl < level do
        let lw = int64 (mipDim r.Width lvl)
        let lh = int64 (mipDim r.Height lvl)
        let lz = if isArr then int64 r.ArraySize else int64 (mipDim r.Depth lvl)
        off <- off + lw * lh * lz * bpp
        lvl <- lvl + 1
    off

let private pixelByteOffset (r: VirglResource) (level: int) (x: int) (y: int) (z: int) : int =
    let lw, lh, _ = levelDims r level
    let baseOff = levelByteOffset r level
    int (baseOff + ((int64 z * int64 lh + int64 y) * int64 lw + int64 x) * int64 (elementBytes r.Target r.Format))

// Overflow-safe box check against level dimensions (uint32 subtraction prevents wrap).
let private isBoxInBounds (b: VirglBox) (lw: int) (lh: int) (lz: int) : bool =
    let ulw = uint32 lw
    let ulh = uint32 lh
    let ulz = uint32 lz
    b.X <= ulw && b.W <= ulw - b.X
    && b.Y <= ulh && b.H <= ulh - b.Y
    && b.Z <= ulz && b.D <= ulz - b.Z

// Compute validated (rowBytes, rowStride, sliceStride, totalExtent) in uint64, overflow-safe.
// A zero stride means defaultRow bytes; a zero layer stride means defaultRows rows.
let private computeTransferLayout
    (target: int)
    (format: int)
    (b: VirglBox)
    (stride: uint32)
    (layerStride: uint32)
    (defaultRow: uint64)
    (defaultRows: uint64)
    (backingLen: int64)
    (offset: uint64)
    : (int * int64 * int64 * uint64) option =
    if backingLen < 0L then None
    else
        let backingU = uint64 backingLen
        if offset > backingU then None
        else
            let rowBytesU = uint64 b.W * uint64 (elementBytes target format)
            let rowStrideU = if stride = 0u then defaultRow else uint64 stride
            // Padding after the final row/slice is not accessed. The products
            // fit in uint64: stride is u32 or a resource row, height is u32.
            let sliceStrideU = if layerStride = 0u then rowStrideU * defaultRows else uint64 layerStride
            let sliceExtent = rowStrideU * uint64 (b.H - 1u) + rowBytesU
            let available = backingU - offset
            if rowStrideU < rowBytesU || sliceStrideU < sliceExtent || sliceExtent > available ||
               uint64 (b.D - 1u) > (available - sliceExtent) / sliceStrideU then None
            else
                let extent = uint64 (b.D - 1u) * sliceStrideU + sliceExtent
                Some (int rowBytesU, int64 rowStrideU, int64 sliceStrideU, extent)

let private clearObjectRefsFromContext (c: VirglContext) (handle: uint32) (objType: int) : unit =
    if objType >= 0 && objType <= VIRGL_OBJECT_MAX && c.BoundObjects.[objType] = handle then
        c.BoundObjects.[objType] <- 0u
    if c.ZsbufHandle = handle then c.ZsbufHandle <- 0u
    let mutable i = 0
    while i < VIRGL_MAX_COLOR_BUFS do
        if c.CbufHandles.[i] = handle then c.CbufHandles.[i] <- 0u
        i <- i + 1

let private detachResourceObjectsFromContext (c: VirglContext) (resId: uint32) : unit =
    let mutable i = 0
    while i < c.Objects.Length do
        let o = c.Objects.[i]
        if o.InUse && o.ResId = resId then
            clearObjectRefsFromContext c o.Handle o.ObjType
            o.InUse <- false
            o.Handle <- 0u
            o.ObjType <- 0
            o.ResId <- 0u
            o.Format <- 0
            o.Level <- 0
            o.FirstLayer <- 0
            o.LastLayer <- 0
        i <- i + 1

let private resetContextSlot (c: VirglContext) : unit =
    c.InUse <- false
    c.CtxId <- 0u
    c.WorkerCtx <- 0u
    c.ContextInit <- 0u
    c.DebugName <- ""
    let mutable i = 0
    while i < c.Attached.Length do
        c.Attached.[i] <- 0u
        i <- i + 1
    let mutable j = 0
    while j < c.Objects.Length do
        let o = c.Objects.[j]
        o.InUse <- false
        o.Handle <- 0u
        o.ObjType <- 0
        o.ResId <- 0u
        o.Format <- 0
        o.Level <- 0
        o.FirstLayer <- 0
        o.LastLayer <- 0
        j <- j + 1
    let mutable k = 0
    while k < c.BoundObjects.Length do
        c.BoundObjects.[k] <- 0u
        k <- k + 1
    let mutable m = 0
    while m < VIRGL_MAX_COLOR_BUFS do
        c.CbufHandles.[m] <- 0u
        m <- m + 1
    c.NrCbufs <- 0
    c.ZsbufHandle <- 0u
    c.HasScissor <- false
    let mutable v = 0
    while v < VIRGL_MAX_VIEWPORTS do
        c.Scissors.[v] <- emptyScissor ()
        c.Viewports.[v] <- emptyViewport ()
        v <- v + 1
    c.EndTransfersCount <- 0

let private requireCtxAndAttachedRes (s: VirglState) (ctxId: uint32) (resId: uint32) : int * int * int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID, -1, -1
    else
        let ri = findResIdx s resId
        if ri < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID, ci, -1
        elif findAttachSlot s.Contexts.[ci] resId < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID, ci, -1
        else VIRTIO_GPU_RESP_OK_NODATA, ci, ri

// Drop the guest IOVA snapshot and its quota charge, never the host pixels.
let private releaseBacking (s: VirglState) (r: VirglResource) : unit =
    s.HostBytes <- s.HostBytes - int64 r.Backing.Length * 8L
    r.Backing <- Array.zeroCreate<int64> 0
    r.BackingBytes <- 0L

let private clearResource (s: VirglState) (r: VirglResource) : unit =
    releaseBacking s r
    s.HostBytes <- s.HostBytes - r.TotalBytes
    s.ActiveResources <- s.ActiveResources - 1
    r.InUse <- false
    r.Id <- 0u
    r.Target <- 0
    r.Format <- 0
    r.Bind <- 0u
    r.Width <- 0
    r.Height <- 0
    r.Depth <- 0
    r.ArraySize <- 0
    r.LastLevel <- 0
    r.NrSamples <- 0u
    r.Flags <- 0u
    r.TotalBytes <- 0L
    r.Pixels <- Array.zeroCreate<byte> 0
    r.Gen <- 0u
    r.Dirty <- false
    r.Rendered <- false
    r.Lease <- 0u
    r.RenderSeq <- 0u
    r.DeferredDetachCtx <- 0u

// ============================================================================
// Delegated execution: the VGW1 exchange with one private worker
//
// The handlers below call the worker after validation and before they commit,
// so a refusal has no local effect. Anything but an exact success or refusal
// retires the state for good, and so does a refused OPEN: the context limit was
// already checked here, and an OPEN is never repeated. The worker never sees guest
// addresses, and no DMA scope is open during an exchange.
//
// All contexts share one resource store. The first attachment of a resource sends
// its pixels under a new generation (ATTACH); further contexts IMPORT that same
// generation. Its shadow, dirty mark and lease belong to the resource, and any
// attached context can read or present it. The last detachment reads it back.
// ============================================================================

let private VGW_MAGIC = 0x31574756u
let private VGW_OPEN = 1u
let private VGW_ATTACH = 2u
let private VGW_WRITE = 3u
let private VGW_SUBMIT = 4u
let private VGW_READ = 5u
let private VGW_DETACH = 6u
let private VGW_CLOSE = 7u
let private VGW_PRESENT = 8u
let private VGW_IMPORT = 9u
let private VGW_WRITE_LAYER = 12u
let private VGW_HDR_SIZE = 32
let private VGW_REPLY_SIZE = 36
let private delegatedMaxTexture = 64UL * 1024UL * 1024UL
let private delegatedMaxBuffer = 16u * 1024u * 1024u

let isDelegated (s: VirglState) : bool =
    match s.Delegate with
    | Some _ -> true
    | None -> false

// The local engine has the normal profile, 0.
let private stateProfile (s: VirglState) : int =
    match s.Delegate with
    | Some d -> d.Profile
    | None -> 0

// A worker needs both the private grant and the accepted VIRGL feature. The
// accepted set may hold transport features too.
let admitWorker (granted: bool) (features: uint64) : bool =
    granted && (features &&& VIRTIO_GPU_F_VIRGL) = VIRTIO_GPU_F_VIRGL

// The unused byte of BGRX8 and RGBX8 is 255 in every delegated shadow, as it is
// in the worker. pixels holds tight texels from start to its end.
let private fillUnusedX (format: int) (pixels: byte[]) (start: int) : unit =
    if format = VIRTIO_GPU_FORMAT_B8G8R8X8_UNORM || format = VIRTIO_GPU_FORMAT_R8G8B8X8_UNORM then
        let mutable at = start + 3
        while at < pixels.Length do
            pixels.[at] <- 255uy
            at <- at + bytesPerPixel

let private writeWorkerHeader
    (d: VirglDelegate) (workerCtx: uint32) (op: uint32) (id: uint32) (gen: uint32) (packet: byte[]) : unit =
    writeU32Le packet 0 VGW_MAGIC
    writeU32Le packet 4 op
    writeU32Le packet 8 d.Epoch
    writeU32Le packet 12 d.Seq
    writeU32Le packet 16 workerCtx
    writeU32Le packet 20 id
    writeU32Le packet 24 gen
    writeU32Le packet 28 (uint32 (packet.Length - VGW_HDR_SIZE))

// Final and idempotent. Every open context is sent a CLOSE, but only while no
// exchange or command is in progress. The answers cannot matter, since the
// revocation follows anyway.
let retireDelegated (s: VirglState) : unit =
    match s.Delegate with
    | None -> ()
    | Some d ->
        if not d.Retired then
            d.Retired <- true
            let closing = Array.zeroCreate<uint32> s.Contexts.Length // 0: nothing to close
            let mutable i = 0
            while i < s.Resources.Length do
                if s.Resources.[i].InUse then clearResource s s.Resources.[i]
                i <- i + 1
            let mutable j = 0
            while j < s.Contexts.Length do
                if not d.Busy then closing.[j] <- s.Contexts.[j].WorkerCtx
                resetContextSlot s.Contexts.[j]
                j <- j + 1
            s.ActiveContexts <- 0
            s.ActiveResources <- 0
            s.HostBytes <- 0L
            s.NextRenderSeq <- 0u
            let mutable k = 0
            while k < closing.Length do
                if closing.[k] <> 0u && d.Seq <> 0u then
                    let packet = Array.zeroCreate<byte> VGW_HDR_SIZE
                    writeWorkerHeader d closing.[k] VGW_CLOSE 0u 0u packet
                    d.Seq <- d.Seq + 1u
                    d.Exchange packet |> ignore
                k <- k + 1
            d.Revoke ()

// The transport must be private to this state. Epoch 0 or an invalid profile yields a
// retired state: revoked once, without any exchange.
let createDelegatedState
    (profile: int) (initialEpoch: uint32) (exchange: byte[] -> byte[] option) (revoke: unit -> unit) : VirglState =
    let limits = { defaultLimits with MaxObjectsPerCtx = 0 }
    let d =
        { Exchange = exchange
          Revoke = revoke
          Profile = profile
          Epoch = initialEpoch
          Seq = 1u
          NextCtx = 1u
          NextGen = 1u
          Busy = false
          Retired = false }
    let s = { createStateWithLimits limits with Delegate = Some d }
    if initialEpoch = 0u || not (isValidWorkerProfile profile) then retireDelegated s
    s

// packet has room for the header before its payload. On OK the reply is exactly
// framed and holds resultBytes of results, or for SUBMIT at most that many in
// whole pairs. After any other code but INVALID_PARAMETER the state is retired.
let private workerCall
    (s: VirglState) (workerCtx: uint32) (op: uint32) (id: uint32) (gen: uint32) (packet: byte[]) (resultBytes: int)
    : int * byte[] =
    match s.Delegate with
    | None -> VIRTIO_GPU_RESP_ERR_UNSPEC, packet
    | Some d ->
        if d.Retired || d.Epoch = 0u || d.Seq = 0u || workerCtx = 0u then
            retireDelegated s
            VIRTIO_GPU_RESP_ERR_UNSPEC, packet
        else
            writeWorkerHeader d workerCtx op id gen packet
            match d.Exchange packet with
            | None ->
                retireDelegated s
                VIRTIO_GPU_RESP_ERR_UNSPEC, packet
            | Some reply ->
                let results = reply.Length - VGW_REPLY_SIZE
                // Retired here means that this answer is stale.
                let framed =
                    not d.Retired && results >= 0
                    && readU32Le reply 0 = VGW_MAGIC
                    && readU32Le reply 4 = op
                    && readU32Le reply 8 = d.Epoch
                    && readU32Le reply 12 = d.Seq
                    && readU32Le reply 16 = workerCtx
                    && readU32Le reply 20 = id
                    && readU32Le reply 24 = gen
                    && readU32Le reply 28 = uint32 (reply.Length - VGW_HDR_SIZE)
                let status = if framed then readU32Le reply VGW_HDR_SIZE else 2u
                let sized =
                    if op = VGW_SUBMIT then results <= resultBytes && (results &&& 7) = 0
                    else results = resultBytes
                if status = 0u && sized then
                    d.Seq <- d.Seq + 1u
                    VIRTIO_GPU_RESP_OK_NODATA, reply
                elif status = 1u && results = 0 && op <> VGW_OPEN then
                    d.Seq <- d.Seq + 1u
                    VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER, reply
                else
                    retireDelegated s
                    VIRTIO_GPU_RESP_ERR_UNSPEC, reply

// A call without payload or results. The local engine has nobody to ask.
let private workerNotify (s: VirglState) (workerCtx: uint32) (op: uint32) (id: uint32) (gen: uint32) : int =
    if not (isDelegated s) then VIRTIO_GPU_RESP_OK_NODATA
    else
        let rc, _ = workerCall s workerCtx op id gen (Array.zeroCreate<byte> VGW_HDR_SIZE) 0
        rc

// Also returns the worker's name for the new context, 0 under the local engine.
let private workerOpen (s: VirglState) : int * uint32 =
    match s.Delegate with
    | None -> VIRTIO_GPU_RESP_OK_NODATA, 0u
    | Some d ->
        let workerCtx = d.NextCtx
        let rc = workerNotify s workerCtx VGW_OPEN 0u 0u
        // Wraps to 0, which refuses the next OPEN.
        if rc = VIRTIO_GPU_RESP_OK_NODATA then d.NextCtx <- workerCtx + 1u
        rc, workerCtx

// Only for a resource without any attachment; otherwise the worker already holds
// its newest pixels, and the context imports them.
let private workerAttach (s: VirglState) (workerCtx: uint32) (r: VirglResource) : int =
    match s.Delegate with
    | None -> VIRTIO_GPU_RESP_OK_NODATA
    | Some d ->
        let gen = d.NextGen
        if gen = 0u then
            retireDelegated s
            VIRTIO_GPU_RESP_ERR_UNSPEC
        else
            // Spent even if the worker refuses: a generation is never sent twice.
            d.NextGen <- gen + 1u
            // Only send base level 0 bytes to VirglWorker (mip levels > 0 are ignored by worker).
            let level0Bytes =
                if r.Target = PIPE_BUFFER then r.Width
                elif isPrivateDepth r.Format then 0
                else r.Width * r.Height * elementBytes r.Target r.Format
            let snapshot = if r.Gen = 0u then 0 else min r.Pixels.Length level0Bytes
            let packet = Array.zeroCreate<byte> (VGW_HDR_SIZE + 40 + snapshot)
            writeU32Le packet 32 (uint32 r.Target)
            writeU32Le packet 36 (uint32 r.Format)
            writeU32Le packet 40 r.Bind
            writeU32Le packet 44 (uint32 r.Width)
            writeU32Le packet 48 (uint32 r.Height)
            writeU32Le packet 52 (uint32 r.Depth)
            writeU32Le packet 56 (uint32 r.ArraySize)
            writeU32Le packet 60 (uint32 r.LastLevel)
            writeU32Le packet 64 r.NrSamples
            writeU32Le packet 68 r.Flags
            copyBytes r.Pixels 0 packet 72 snapshot
            let rc, _ = workerCall s workerCtx VGW_ATTACH r.Id gen packet 0
            if rc = VIRTIO_GPU_RESP_OK_NODATA then
                r.Gen <- gen
                r.Dirty <- false
                r.Rendered <- false
                r.Lease <- 0u
            rc

// Bring the shadow up to date through a context which has the resource attached.
// Never dirty under the local engine.
let private syncShadow (s: VirglState) (workerCtx: uint32) (r: VirglResource) : int =
    if not r.Dirty || r.Target = PIPE_BUFFER || isPrivateDepth r.Format then VIRTIO_GPU_RESP_OK_NODATA
    else
        let level0Bytes =
            if r.Target = PIPE_BUFFER then r.Width
            elif isPrivateDepth r.Format then 0
            else r.Width * r.Height * elementBytes r.Target r.Format
        if r.Pixels.Length = 0 && not (isPrivateDepth r.Format) && r.TotalBytes > 0L then
            r.Pixels <- Array.zeroCreate<byte> (int r.TotalBytes)
        let size = min r.Pixels.Length level0Bytes
        let rc, reply = workerCall s workerCtx VGW_READ r.Id r.Gen (Array.zeroCreate<byte> VGW_HDR_SIZE) size
        if rc = VIRTIO_GPU_RESP_OK_NODATA then
            copyBytes reply VGW_REPLY_SIZE r.Pixels 0 size
            fillUnusedX r.Format r.Pixels 0
            r.Dirty <- false
        rc

// req is a complete, exactly framed SUBMIT_3D request. Its stream is opaque.
let private workerSubmit (s: VirglState) (ctxId: uint32) (req: byte[]) : int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID
    else
        let packet = Array.zeroCreate<byte> req.Length
        copyBytes req VIRTIO_GPU_SUBMIT_3D_HDR_SIZE packet VGW_HDR_SIZE (req.Length - VGW_HDR_SIZE)
        let rc, reply = workerCall s s.Contexts.[ci].WorkerCtx VGW_SUBMIT 0u 0u packet (s.Limits.MaxResources * 8)
        if rc <> VIRTIO_GPU_RESP_OK_NODATA then rc
        else
            // Check every reported target before marking any.
            let count = (reply.Length - VGW_REPLY_SIZE) / 8
            let mutable ok = true
            let mutable i = 0
            while i < count && ok do
                let id = readU32Le reply (VGW_REPLY_SIZE + i * 8)
                let ri = findResIdx s id
                if ri < 0 || findAttachSlot s.Contexts.[ci] id < 0 then ok <- false
                else
                    let r = s.Resources.[ri]
                    ok <- (r.Target = PIPE_TEXTURE_2D || r.Target = PIPE_TEXTURE_2D_ARRAY
                           || r.Target = PIPE_TEXTURE_CUBE || r.Target = PIPE_TEXTURE_3D)
                          && (r.Bind &&& 2u) <> 0u
                          && readU32Le reply (VGW_REPLY_SIZE + i * 8 + 4) = r.Gen
                    let mutable j = 0
                    while j < i && ok do
                        if readU32Le reply (VGW_REPLY_SIZE + j * 8) = id then ok <- false
                        j <- j + 1
                i <- i + 1
            if not ok then
                retireDelegated s
                VIRTIO_GPU_RESP_ERR_UNSPEC
            else
                let mutable k = 0
                while k < count do
                    let r = s.Resources.[findResIdx s (readU32Le reply (VGW_REPLY_SIZE + k * 8))]
                    r.Dirty <- true
                    r.Rendered <- true
                    r.Lease <- 0u
                    s.NextRenderSeq <- s.NextRenderSeq + 1u
                    r.RenderSeq <- s.NextRenderSeq
                    k <- k + 1
                VIRTIO_GPU_RESP_OK_NODATA

// Texture binds: render 0x2, sampler 0x8, display 0x80, scanout 0x40000, shared
// 0x100000 and linear 0x400000. Display and scanout images must be renderable.
// Depth/stencil takes exactly its own bind, 0x1, and only when the profile has it.
// A buffer takes exactly one of two binds: vertex 0x10, or 0x20, with which Mesa's
// stream uploader creates the buffer that it fills with vertices. Gallium calls 0x20
// an index buffer, but accepting it here promises no indexed drawing.
let private delegatedShapeOk
    (profile: int) (target: uint32) (format: uint32) (bind: uint32) (width: uint32) (height: uint32) : bool =
    let isTexTarget =
        target = uint32 PIPE_TEXTURE_2D
        || (supportsShaderProfile profile
            && (target = uint32 PIPE_TEXTURE_3D || target = uint32 PIPE_TEXTURE_CUBE || target = uint32 PIPE_TEXTURE_2D_ARRAY))
    if isTexTarget then
        let bpp = uint64 (formatBpp (int format))
        bpp > 0UL
        && ((isPrivateDepth (int format) && (bind &&& 1u) <> 0u && supportsDepth24Stencil8 profile)
            || (isFormatSupported (int format)
                && (bind ||| 0x54008Au) = 0x54008Au
                && (bind &&& 10u) <> 0u
                && ((bind &&& 0x40080u) = 0u || (bind &&& 2u) <> 0u)))
        && width <= 4096u && height <= 4096u
        && uint64 width * uint64 height * bpp <= delegatedMaxTexture
    else
        let allowedBufBind = if supportsShaderProfile profile then 0x47Au else 0x30u
        target = uint32 PIPE_BUFFER && format = 64u && bind <> 0u && (bind &&& ~~~allowedBufBind) = 0u
        && width <= delegatedMaxBuffer

// ============================================================================
// Control command handlers
// ============================================================================

let private handleCtxCreate (s: VirglState) (ctxId: uint32) (contextInit: uint32) (debugName: string) : int =
    if ctxId = 0u || findCtxIdx s ctxId >= 0 then VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID
    // The emulated device negotiates VIRGL only, not CONTEXT_INIT.
    elif contextInit <> 0u then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    elif debugName.Length > VIRTIO_GPU_MAX_DEBUG_NAME then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        let slot = findFreeCtxIdx s
        if slot < 0 then VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY
        else
            let rc, workerCtx = workerOpen s
            if rc = VIRTIO_GPU_RESP_OK_NODATA then
                let c = s.Contexts.[slot]
                resetContextSlot c
                c.InUse <- true
                c.CtxId <- ctxId
                c.WorkerCtx <- workerCtx
                c.ContextInit <- contextInit
                c.DebugName <- debugName
                s.ActiveContexts <- s.ActiveContexts + 1
            rc

// The last attachment is gone, and with it the image that could be presented.
let private dropRender (r: VirglResource) : unit =
    r.Rendered <- false
    r.Lease <- 0u

let private handleCtxDestroy (s: VirglState) (ctxId: uint32) : int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID
    else
        let c = s.Contexts.[ci]
        // The resources outlive the context, so fetch what the worker would drop
        // with its last attachment. CLOSE detaches everything from this context.
        let mutable rc = VIRTIO_GPU_RESP_OK_NODATA
        let mutable i = 0
        while i < s.Resources.Length && rc = VIRTIO_GPU_RESP_OK_NODATA do
            let r = s.Resources.[i]
            if r.InUse && (isOnlyUser s ci r || r.DeferredDetachCtx = c.WorkerCtx) then
                rc <- syncShadow s c.WorkerCtx r
            i <- i + 1
        if rc = VIRTIO_GPU_RESP_OK_NODATA then rc <- workerNotify s c.WorkerCtx VGW_CLOSE 0u 0u
        if rc = VIRTIO_GPU_RESP_OK_NODATA then
            let mutable j = 0
            while j < s.Resources.Length do
                let r = s.Resources.[j]
                if r.InUse && (isOnlyUser s ci r || r.DeferredDetachCtx = c.WorkerCtx) then
                    r.DeferredDetachCtx <- 0u
                    dropRender r
                j <- j + 1
            resetContextSlot c
            s.ActiveContexts <- s.ActiveContexts - 1
            match s.Delegate with
            | Some d when s.ActiveContexts = 0 ->
                // Wraps to 0, which refuses the next OPEN.
                d.Epoch <- d.Epoch + 1u
                d.Seq <- 1u
                d.NextCtx <- 1u
            | _ -> ()
        rc

let private handleCtxAttachResource (s: VirglState) (ctxId: uint32) (resId: uint32) : int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID
    else
        let ri = findResIdx s resId
        if ri < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
        else
            let c = s.Contexts.[ci]
            if findAttachSlot c resId >= 0 then VIRTIO_GPU_RESP_OK_NODATA
            else
                let free = findAttachSlot c 0u
                if free < 0 then VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY
                else
                    let r = s.Resources.[ri]
                    let rc =
                        if r.DeferredDetachCtx = c.WorkerCtx && r.DeferredDetachCtx <> 0u then
                            // Already attached to this exact worker context on GPU!
                            r.DeferredDetachCtx <- 0u
                            VIRTIO_GPU_RESP_OK_NODATA
                        elif r.DeferredDetachCtx <> 0u then
                            // GPU-resident zero-copy handoff: import into new ctx, then detach old ctx!
                            let oldCtx = r.DeferredDetachCtx
                            let irc = workerNotify s c.WorkerCtx VGW_IMPORT resId r.Gen
                            if irc <> VIRTIO_GPU_RESP_OK_NODATA then irc
                            else
                                r.DeferredDetachCtx <- 0u
                                workerNotify s oldCtx VGW_DETACH resId r.Gen
                        elif findUserIdx s ci resId >= 0 then workerNotify s c.WorkerCtx VGW_IMPORT resId r.Gen
                        else workerAttach s c.WorkerCtx r
                    if rc = VIRTIO_GPU_RESP_OK_NODATA then c.Attached.[free] <- resId
                    rc

let private handleCtxDetachResource (s: VirglState) (ctxId: uint32) (resId: uint32) : int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID
    else
        let c = s.Contexts.[ci]
        let slot = findAttachSlot c resId
        let ri = findResIdx s resId
        // Id 0 matches a free slot. The local engine has always accepted that.
        if slot < 0 || (ri < 0 && isDelegated s) then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
        else
            let rc =
                if ri < 0 then VIRTIO_GPU_RESP_OK_NODATA
                elif isDelegated s then
                    let r = s.Resources.[ri]
                    let only = isOnlyUser s ci r
                    if only then
                        // Defer VGW_DETACH until RESOURCE_UNREF / re-attach / CTX_DESTROY
                        // to eliminate bogus full-frame GPU readbacks when freeing textures.
                        r.DeferredDetachCtx <- c.WorkerCtx
                        VIRTIO_GPU_RESP_OK_NODATA
                    else
                        workerNotify s c.WorkerCtx VGW_DETACH resId r.Gen
                else
                    VIRTIO_GPU_RESP_OK_NODATA
            if rc = VIRTIO_GPU_RESP_OK_NODATA then
                detachResourceObjectsFromContext c resId
                c.Attached.[slot] <- 0u
            rc

let private handleResourceCreate3D
    (s: VirglState)
    (resId: uint32)
    (target: uint32)
    (format: uint32)
    (bind: uint32)
    (width: uint32)
    (height: uint32)
    (depth: uint32)
    (arraySize: uint32)
    (lastLevel: uint32)
    (nrSamples: uint32)
    (flags: uint32)
    (sharedResources: int)
    (sharedBytes: int64)
    : int =
    if resId = 0u || findResIdx s resId >= 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    elif isDelegated s
         && not (delegatedShapeOk (stateProfile s) target format bind width height
                 && (if target = uint32 PIPE_BUFFER then lastLevel = 0u && nrSamples = 0u
                     else lastLevel < uint32 s.Limits.MaxLevels && nrSamples <= 4u)
                 && flags = 0u) then
        VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    elif target > uint32 PIPE_TEXTURE_CUBE_ARRAY then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    elif target = uint32 PIPE_BUFFER && format <> 64u then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    // Under delegation the shape check above has already vetted a depth format.
    elif target <> uint32 PIPE_BUFFER && not (isFormatSupported (int format))
         && not (isDelegated s && isPrivateDepth (int format)) then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    elif width = 0u || height = 0u || depth = 0u || arraySize = 0u then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    elif (target <> uint32 PIPE_BUFFER && width > uint32 s.Limits.MaxWidth) || width > 0x7fffffffu
         || height > uint32 s.Limits.MaxHeight
         || depth > uint32 s.Limits.MaxDepth
         || arraySize > uint32 s.Limits.MaxArraySize
         || lastLevel >= uint32 s.Limits.MaxLevels
         || nrSamples > maxMsaaSamples then
        VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        let tgt = int target
        let targetValid =
            if tgt = PIPE_BUFFER then
                height = 1u && depth = 1u && arraySize = 1u && lastLevel = 0u && nrSamples = 0u
            elif tgt = PIPE_TEXTURE_1D then
                height = 1u && depth = 1u && arraySize = 1u
            elif tgt = PIPE_TEXTURE_2D || tgt = PIPE_TEXTURE_RECT then
                depth = 1u && arraySize = 1u
            elif tgt = PIPE_TEXTURE_3D then
                arraySize = 1u
            elif tgt = PIPE_TEXTURE_CUBE then
                width = height && depth = 1u && arraySize = 6u
            elif tgt = PIPE_TEXTURE_1D_ARRAY then
                height = 1u && depth = 1u
            elif tgt = PIPE_TEXTURE_2D_ARRAY then
                depth = 1u
            else
                // PIPE_TEXTURE_CUBE_ARRAY
                width = height && depth = 1u && arraySize >= 6u && (arraySize % 6u = 0u)
        if not targetValid then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            let slot = findFreeResIdx s
            if slot < 0 || sharedResources >= s.Limits.MaxResources - s.ActiveResources then
                VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY
            else
                let totalBytes =
                    computeResourceBytes
                        s.Limits.MaxHostBytes
                        tgt
                        (int format)
                        (int width)
                        (int height)
                        (int depth)
                        (int arraySize)
                        (int lastLevel)
                if totalBytes < 0L || totalBytes > 0x7fffffffL ||
                   totalBytes > s.Limits.MaxHostBytes - sharedBytes - s.HostBytes then
                    VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY
                else
                    let r = s.Resources.[slot]
                    r.InUse <- true
                    r.Id <- resId
                    r.Target <- tgt
                    r.Format <- int format
                    r.Bind <- bind
                    r.Width <- int width
                    r.Height <- int height
                    r.Depth <- int depth
                    r.ArraySize <- int arraySize
                    r.LastLevel <- int lastLevel
                    r.NrSamples <- nrSamples
                    r.Flags <- flags
                    r.TotalBytes <- totalBytes
                    // Delegated resources live on the GPU; allocate CPU shadow lazily only if syncShadow is ever called.
                    r.Pixels <- Array.zeroCreate<byte> (if isPrivateDepth r.Format || isDelegated s then 0 else int totalBytes)
                    s.ActiveResources <- s.ActiveResources + 1
                    s.HostBytes <- s.HostBytes + totalBytes
                    VIRTIO_GPU_RESP_OK_NODATA

// The control queue lost its DMA view. IOVAs checked under the old one must
// not be used under its replacement; the guest has to attach again. A delegated
// state is retired instead: its worker's authority ends with the queue.
let dropAllBacking (s: VirglState) : unit =
    retireDelegated s
    let mutable i = 0
    while i < s.Resources.Length do
        releaseBacking s s.Resources.[i]
        i <- i + 1

// req holds a complete RESOURCE_ATTACH_BACKING header.
let private attachBacking (s: VirglState) (req: byte[]) (dma: VirglDma) : int =
    let ri = findResIdx s (readU32Le req 24)
    let entries = readU32Le req 28
    if ri < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    elif entries = 0u || entries > uint32 defaultMaxBackingEntries ||
         req.Length <> VIRTIO_GPU_ATTACH_BACKING_HDR_SIZE + int entries * VIRTIO_GPU_MEM_ENTRY_SIZE then
        VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    elif s.Resources.[ri].Backing.Length <> 0 then VIRTIO_GPU_RESP_ERR_UNSPEC
    else
        let count = int entries
        let metadata = int64 count * 16L
        // Bound the total before any translation, which bounds the pages that
        // the checks below can visit.
        let mutable total = 0L
        let mutable ok = true
        let mutable i = 0
        while i < count && ok do
            let at = VIRTIO_GPU_ATTACH_BACKING_HDR_SIZE + i * VIRTIO_GPU_MEM_ENTRY_SIZE
            let address = int64 (readU64Le req at)
            let length = int64 (readU32Le req (at + 8))
            if address < 0L || length = 0L || length > defaultMaxHostBytes - total ||
               length - 1L > 0x7FFFFFFFFFFFFFFFL - address then ok <- false
            else total <- total + length
            i <- i + 1
        if not ok then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        elif metadata > s.Limits.MaxHostBytes - dma.SharedBytes - s.HostBytes then
            VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY
        else
            let mutable j = 0
            while j < count && ok do
                let at = VIRTIO_GPU_ATTACH_BACKING_HDR_SIZE + j * VIRTIO_GPU_MEM_ENTRY_SIZE
                ok <- dma.Check (int64 (readU64Le req at)) (int64 (readU32Le req (at + 8)))
                j <- j + 1
            if not ok then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
            else
                s.HostBytes <- s.HostBytes + metadata
                let pairs = Array.zeroCreate<int64> (count * 2)
                let mutable k = 0
                while k < count do
                    let at = VIRTIO_GPU_ATTACH_BACKING_HDR_SIZE + k * VIRTIO_GPU_MEM_ENTRY_SIZE
                    pairs.[k * 2] <- int64 (readU64Le req at)
                    pairs.[k * 2 + 1] <- int64 (readU32Le req (at + 8))
                    k <- k + 1
                let r = s.Resources.[ri]
                r.Backing <- pairs
                r.BackingBytes <- total
                VIRTIO_GPU_RESP_OK_NODATA

// Idempotent for a known resource, like the 2D path.
let private detachBacking (s: VirglState) (resId: uint32) : int =
    let ri = findResIdx s resId
    if ri < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    else
        releaseBacking s s.Resources.[ri]
        VIRTIO_GPU_RESP_OK_NODATA

let private handleResourceUnref (s: VirglState) (resId: uint32) : int =
    let ri = findResIdx s resId
    if ri < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    else
        let r = s.Resources.[ri]
        // Nobody can want the pixels any more, so they are not read back.
        let mutable rc = VIRTIO_GPU_RESP_OK_NODATA
        let mutable detached = 0
        if r.DeferredDetachCtx <> 0u then
            rc <- workerNotify s r.DeferredDetachCtx VGW_DETACH resId r.Gen
            if rc = VIRTIO_GPU_RESP_OK_NODATA then
                r.DeferredDetachCtx <- 0u
                detached <- detached + 1
        let mutable i = 0
        while i < s.Contexts.Length && rc = VIRTIO_GPU_RESP_OK_NODATA do
            let c = s.Contexts.[i]
            if c.InUse && findAttachSlot c resId >= 0 then
                rc <- workerNotify s c.WorkerCtx VGW_DETACH resId r.Gen
                if rc = VIRTIO_GPU_RESP_OK_NODATA then detached <- detached + 1
            i <- i + 1
        if rc <> VIRTIO_GPU_RESP_OK_NODATA then
            // The worker dropped some attachments but not all: neither keeping nor
            // releasing the resource would match it.
            if detached > 0 then
                retireDelegated s
                rc <- VIRTIO_GPU_RESP_ERR_UNSPEC
        else
            let mutable ci = 0
            while ci < s.Contexts.Length do
                let c = s.Contexts.[ci]
                if c.InUse then
                    detachResourceObjectsFromContext c resId
                    let slot = findAttachSlot c resId
                    if slot >= 0 then c.Attached.[slot] <- 0u
                ci <- ci + 1
            clearResource s r
        rc

// Yield (IOVA, pixel offset, length) for layers x rows runs of run bytes.
// The caller proved that every run lies inside the backing and the pixels.
// Guest offsets only grow, so one pass over the entries serves all runs.
let private walkBacking
    (pairs: int64[])
    (guestStart: int64)
    (rowStride: int64)
    (sliceStride: int64)
    (hostStart: int)
    (hostRow: int)
    (hostSlice: int)
    (run: int)
    (rows: int)
    (layers: int)
    (visit: int64 -> int -> int -> bool)
    : bool =
    let mutable entry = 0
    let mutable entryStart = 0L
    let mutable ok = true
    let mutable z = 0
    while z < layers && ok do
        let mutable y = 0
        while y < rows && ok do
            let guest = guestStart + int64 z * sliceStride + int64 y * rowStride
            let host = hostStart + z * hostSlice + y * hostRow
            let mutable moved = 0
            while moved < run && ok do
                let at = guest + int64 moved
                while at - entryStart >= pairs.[entry * 2 + 1] do
                    entryStart <- entryStart + pairs.[entry * 2 + 1]
                    entry <- entry + 1
                let within = at - entryStart
                let n = int (min (int64 (run - moved)) (pairs.[entry * 2 + 1] - within))
                ok <- visit (pairs.[entry * 2] + within) (host + moved) n
                moved <- moved + n
            y <- y + 1
        z <- z + 1
    ok

// Gather one validated upload box straight into its WRITE packet, and publish it
// to the shadow only once the worker has it. Delegated resources have one layer.
let private workerWrite
    (s: VirglState)
    (workerCtx: uint32)
    (dma: VirglDma)
    (r: VirglResource)
    (box: VirglBox)
    (guestStart: int64)
    (rowBytes: int)
    (rowStride: int64)
    (hostStart: int)
    (hostRow: int)
    : int =
    let rows = int box.H
    let data = VGW_HDR_SIZE + 16
    let packet = Array.zeroCreate<byte> (data + rowBytes * rows)
    writeU32Le packet 32 box.X
    writeU32Le packet 36 box.Y
    writeU32Le packet 40 box.W
    writeU32Le packet 44 box.H
    let joined = rows = 1 || rowStride = int64 rowBytes
    let run = if joined then rowBytes * rows else rowBytes
    let runs = if joined then 1 else rows
    let pairs = r.Backing
    let walk (visit: int64 -> int -> int -> bool) : bool =
        walkBacking pairs guestStart rowStride 0L data rowBytes 0 run runs 1 visit
    if not (dma.Transfer true packet walk) then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        fillUnusedX r.Format packet data
        let rc, _ = workerCall s workerCtx VGW_WRITE r.Id r.Gen packet 0
        if rc = VIRTIO_GPU_RESP_OK_NODATA then
            if r.Target = PIPE_BUFFER then
                // Buffers cannot be read back via VGW_READ, so keep tiny CPU shadow in sync.
                if r.Pixels.Length = 0 && r.TotalBytes > 0L then
                    r.Pixels <- Array.zeroCreate<byte> (int r.TotalBytes)
                if r.Pixels.Length >= hostStart + rowBytes * rows then
                    copyBytes packet data r.Pixels hostStart (rowBytes * rows)
                r.Dirty <- false
            else
                // Worker holds the authoritative GPU copy; mark Dirty so any later TRANSFER_FROM_HOST_3D syncs from worker.
                r.Dirty <- true
            r.Rendered <- false
            r.Lease <- 0u
        rc

let private workerWriteLayer
    (s: VirglState)
    (workerCtx: uint32)
    (dma: VirglDma)
    (r: VirglResource)
    (box: VirglBox)
    (layer: uint32)
    (guestStart: int64)
    (rowBytes: int)
    (rowStride: int64)
    : int =
    let rows = int box.H
    let data = VGW_HDR_SIZE + 20
    let packet = Array.zeroCreate<byte> (data + rowBytes * rows)
    writeU32Le packet 32 box.X
    writeU32Le packet 36 box.Y
    writeU32Le packet 40 layer
    writeU32Le packet 44 box.W
    writeU32Le packet 48 box.H
    let joined = rows = 1 || rowStride = int64 rowBytes
    let run = if joined then rowBytes * rows else rowBytes
    let runs = if joined then 1 else rows
    let pairs = r.Backing
    let walk (visit: int64 -> int -> int -> bool) : bool =
        walkBacking pairs guestStart rowStride 0L data rowBytes 0 run runs 1 visit
    if not (dma.Transfer true packet walk) then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        fillUnusedX r.Format packet data
        let rc, _ = workerCall s workerCtx VGW_WRITE_LAYER r.Id r.Gen packet 0
        if rc = VIRTIO_GPU_RESP_OK_NODATA then
            r.Dirty <- true
            r.Rendered <- false
            r.Lease <- 0u
        rc

let private transfer3D
    (s: VirglState)
    (dma: VirglDma)
    (toHost: bool)
    (ctxId: uint32)
    (resId: uint32)
    (level: uint32)
    (box: VirglBox)
    (offset: uint64)
    (stride: uint32)
    (layerStride: uint32)
    : int =
    let rc, ci, ri = requireCtxAndAttachedRes s ctxId resId
    if rc <> VIRTIO_GPU_RESP_OK_NODATA then rc
    else
        let workerCtx = s.Contexts.[ci].WorkerCtx
        let r = s.Resources.[ri]
        // Private depth has no transfers at all, not even empty ones.
        if isPrivateDepth r.Format || level > uint32 r.LastLevel then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            let lvl = int level
            let lw, lh, lz = levelDims r lvl
            if not (isBoxInBounds box lw lh lz) then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
            elif r.Backing.Length = 0 then VIRTIO_GPU_RESP_ERR_UNSPEC
            elif box.W = 0u || box.H = 0u || box.D = 0u then VIRTIO_GPU_RESP_OK_NODATA
            else
                // The offset already names the box origin. As in virglrenderer,
                // zero strides mean the full row and height of the mip level.
                let hostRow = lw * elementBytes r.Target r.Format
                let hostSlice = hostRow * lh
                match computeTransferLayout r.Target r.Format box stride layerStride (uint64 hostRow) (uint64 lh) r.BackingBytes offset with
                | None -> VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                | Some (rowBytes, rowStride, sliceStride, _) ->
                    let bh = int box.H
                    let bd = int box.D
                    let hostStart = pixelByteOffset r lvl (int box.X) (int box.Y) (int box.Z)
                    // Merge rows, then slices, that are adjacent on both sides.
                    let joinRows = bh = 1 || (rowBytes = hostRow && rowStride = int64 hostRow)
                    let joinSlices =
                        joinRows && (bd = 1 || (rowBytes * bh = hostSlice && sliceStride = int64 hostSlice))
                    let run =
                        if joinSlices then rowBytes * bh * bd
                        elif joinRows then rowBytes * bh
                        else rowBytes
                    let rows = if joinRows then 1 else bh
                    let layers = if joinSlices then 1 else bd
                    let guestStart = int64 offset
                    if toHost && isDelegated s then
                        if level > 0u || (r.Target <> PIPE_TEXTURE_CUBE && box.Z > 0u) then VIRTIO_GPU_RESP_OK_NODATA
                        elif r.Target = PIPE_TEXTURE_CUBE then
                            let mutable faceRc = VIRTIO_GPU_RESP_OK_NODATA
                            let mutable f = 0
                            while faceRc = VIRTIO_GPU_RESP_OK_NODATA && f < bd do
                                faceRc <- workerWriteLayer s workerCtx dma r box (box.Z + uint32 f) (guestStart + int64 f * sliceStride) rowBytes rowStride
                                f <- f + 1
                            faceRc
                        else workerWrite s workerCtx dma r box guestStart rowBytes rowStride hostStart hostRow
                    else
                        let synced = syncShadow s workerCtx r
                        if synced <> VIRTIO_GPU_RESP_OK_NODATA then synced
                        else
                            if r.Pixels.Length = 0 && r.TotalBytes > 0L then
                                r.Pixels <- Array.zeroCreate<byte> (int r.TotalBytes)
                                if isDelegated s then fillUnusedX r.Format r.Pixels 0
                            let pairs = r.Backing
                            let walk (visit: int64 -> int -> int -> bool) : bool =
                                walkBacking pairs guestStart rowStride sliceStride hostStart hostRow hostSlice run rows layers visit
                            if dma.Transfer toHost r.Pixels walk then VIRTIO_GPU_RESP_OK_NODATA
                            else VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER

// ============================================================================
// Virgl3D command stream validator & software executor (SUBMIT_3D)
// ============================================================================

let private validateCommandFraming (words: uint32[]) : int =
    let total = words.Length
    let mutable pos = 0
    let mutable rc = VIRTIO_GPU_RESP_OK_NODATA
    while pos < total && rc = VIRTIO_GPU_RESP_OK_NODATA do
        let cmd0 = words.[pos]
        let ccmd = int (cmd0 &&& 0xFFu)
        let objType = int ((cmd0 >>> 8) &&& 0xFFu)
        let len = int ((cmd0 >>> 16) &&& 0xFFFFu)
        let remaining = total - pos - 1
        if len > remaining then
            rc <- VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            let payloadOk =
                if ccmd = VIRGL_CCMD_NOP then true
                elif ccmd = VIRGL_CCMD_CREATE_OBJECT then
                    if objType < 1 || objType > VIRGL_OBJECT_MAX then false
                    elif objType = VIRGL_OBJECT_SURFACE then len = 5
                    elif objType = VIRGL_OBJECT_SAMPLER_VIEW then len >= 2
                    else len >= 1
                elif ccmd = VIRGL_CCMD_BIND_OBJECT then
                    objType >= 1 && objType <= VIRGL_OBJECT_MAX && len = 1
                elif ccmd = VIRGL_CCMD_DESTROY_OBJECT then
                    len = 1
                elif ccmd = VIRGL_CCMD_SET_VIEWPORT_STATE then
                    len >= 7 && ((len - 1) % 6 = 0)
                elif ccmd = VIRGL_CCMD_SET_FRAMEBUFFER_STATE then
                    if len < 2 then false
                    else
                        let nrCbufs = words.[pos + 1]
                        nrCbufs <= uint32 VIRGL_MAX_COLOR_BUFS && len = 2 + int nrCbufs
                elif ccmd = VIRGL_CCMD_SET_SCISSOR_STATE then
                    len >= 3 && ((len - 1) % 2 = 0)
                elif ccmd = VIRGL_CCMD_CLEAR then
                    len = 8
                elif ccmd = VIRGL_CCMD_DRAW_VBO then
                    // No shader execution: refuse the stream before it runs
                    // rather than report a draw that never happened.
                    false
                elif ccmd = VIRGL_CCMD_RESOURCE_INLINE_WRITE then
                    len >= 11
                elif ccmd = VIRGL_CCMD_BLIT then
                    len = 21
                elif ccmd = VIRGL_CCMD_RESOURCE_COPY_REGION then
                    len = 13 && objType = 0
                elif ccmd = VIRGL_CCMD_END_TRANSFERS then
                    len = 0
                else
                    false
            if not payloadOk then
                rc <- VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
            else
                pos <- pos + 1 + len
    rc

let private execCreateObject (s: VirglState) (c: VirglContext) (objType: int) (words: uint32[]) (p: int) : int =
    let handle = words.[p]
    if handle = 0u || findObjIdx c handle >= 0 then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        let slot = findFreeObjIdx c
        if slot < 0 then VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY
        else
            if objType = VIRGL_OBJECT_SURFACE then
                let resId = words.[p + 1]
                let fmt = int words.[p + 2]
                let level = words.[p + 3]
                let layerWord = words.[p + 4]
                let firstLayer = int (layerWord &&& 0xFFFFu)
                let lastLayer = int ((layerWord >>> 16) &&& 0xFFFFu)
                let ri = findResIdx s resId
                if ri < 0 || findAttachSlot c resId < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
                elif s.Resources.[ri].Target = PIPE_BUFFER || not (isFormatSupported fmt) then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                else
                    let r = s.Resources.[ri]
                    let maxLayer = if isArrayTarget r.Target then r.ArraySize else mipDim r.Depth (int level)
                    if level > uint32 r.LastLevel || firstLayer > lastLayer || lastLayer >= maxLayer then
                        VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                    else
                        let o = c.Objects.[slot]
                        o.InUse <- true
                        o.Handle <- handle
                        o.ObjType <- objType
                        o.ResId <- resId
                        o.Format <- fmt
                        o.Level <- int level
                        o.FirstLayer <- firstLayer
                        o.LastLayer <- lastLayer
                        VIRTIO_GPU_RESP_OK_NODATA
            elif objType = VIRGL_OBJECT_SAMPLER_VIEW then
                let resId = words.[p + 1]
                let ri = findResIdx s resId
                if ri < 0 || findAttachSlot c resId < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
                else
                    let o = c.Objects.[slot]
                    o.InUse <- true
                    o.Handle <- handle
                    o.ObjType <- objType
                    o.ResId <- resId
                    o.Format <- s.Resources.[ri].Format
                    o.Level <- 0
                    o.FirstLayer <- 0
                    o.LastLayer <- 0
                    VIRTIO_GPU_RESP_OK_NODATA
            else
                let o = c.Objects.[slot]
                o.InUse <- true
                o.Handle <- handle
                o.ObjType <- objType
                o.ResId <- 0u
                o.Format <- 0
                o.Level <- 0
                o.FirstLayer <- 0
                o.LastLayer <- 0
                VIRTIO_GPU_RESP_OK_NODATA

let private execBindObject (c: VirglContext) (objType: int) (handle: uint32) : int =
    if handle = 0u then
        c.BoundObjects.[objType] <- 0u
        VIRTIO_GPU_RESP_OK_NODATA
    else
        let idx = findObjIdx c handle
        if idx < 0 || c.Objects.[idx].ObjType <> objType then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            c.BoundObjects.[objType] <- handle
            VIRTIO_GPU_RESP_OK_NODATA

let private execDestroyObject (c: VirglContext) (handle: uint32) : int =
    let idx = findObjIdx c handle
    if idx < 0 then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        let o = c.Objects.[idx]
        clearObjectRefsFromContext c handle o.ObjType
        o.InUse <- false
        o.Handle <- 0u
        o.ObjType <- 0
        o.ResId <- 0u
        o.Format <- 0
        o.Level <- 0
        o.FirstLayer <- 0
        o.LastLayer <- 0
        VIRTIO_GPU_RESP_OK_NODATA

let private execSetViewportState (c: VirglContext) (words: uint32[]) (p: int) (len: int) : int =
    let startSlot = words.[p]
    let count = (len - 1) / 6
    if startSlot > uint32 VIRGL_MAX_VIEWPORTS || uint32 count > uint32 VIRGL_MAX_VIEWPORTS - startSlot then
        VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        let mutable i = 0
        while i < count do
            let at = p + 1 + i * 6
            c.Viewports.[int startSlot + i] <-
                { ScaleXBits = words.[at]
                  ScaleYBits = words.[at + 1]
                  ScaleZBits = words.[at + 2]
                  TranslateXBits = words.[at + 3]
                  TranslateYBits = words.[at + 4]
                  TranslateZBits = words.[at + 5] }
            i <- i + 1
        VIRTIO_GPU_RESP_OK_NODATA

let private validateSurfaceHandle (s: VirglState) (c: VirglContext) (handle: uint32) : int =
    if handle = 0u then VIRTIO_GPU_RESP_OK_NODATA
    else
        let oi = findObjIdx c handle
        if oi < 0 || c.Objects.[oi].ObjType <> VIRGL_OBJECT_SURFACE then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            let resId = c.Objects.[oi].ResId
            if findResIdx s resId < 0 || findAttachSlot c resId < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
            else VIRTIO_GPU_RESP_OK_NODATA

let private execSetFramebufferState (s: VirglState) (c: VirglContext) (words: uint32[]) (p: int) : int =
    let nrCbufs = int words.[p]
    let zsbuf = words.[p + 1]
    let mutable rc = validateSurfaceHandle s c zsbuf
    let mutable i = 0
    while i < nrCbufs && rc = VIRTIO_GPU_RESP_OK_NODATA do
        rc <- validateSurfaceHandle s c words.[p + 2 + i]
        i <- i + 1
    if rc <> VIRTIO_GPU_RESP_OK_NODATA then rc
    else
        c.NrCbufs <- nrCbufs
        c.ZsbufHandle <- zsbuf
        let mutable j = 0
        while j < VIRGL_MAX_COLOR_BUFS do
            c.CbufHandles.[j] <- if j < nrCbufs then words.[p + 2 + j] else 0u
            j <- j + 1
        VIRTIO_GPU_RESP_OK_NODATA

let private execSetScissorState (c: VirglContext) (words: uint32[]) (p: int) (len: int) : int =
    let startSlot = words.[p]
    let count = (len - 1) / 2
    if startSlot > uint32 VIRGL_MAX_VIEWPORTS || uint32 count > uint32 VIRGL_MAX_VIEWPORTS - startSlot then
        VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        let mutable ok = true
        let mutable i = 0
        while i < count && ok do
            let at = p + 1 + i * 2
            let minXY = words.[at]
            let maxXY = words.[at + 1]
            let minX = int (minXY &&& 0xFFFFu)
            let minY = int ((minXY >>> 16) &&& 0xFFFFu)
            let maxX = int (maxXY &&& 0xFFFFu)
            let maxY = int ((maxXY >>> 16) &&& 0xFFFFu)
            if minX > maxX || minY > maxY then ok <- false
            i <- i + 1
        if not ok then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            let mutable j = 0
            while j < count do
                let at = p + 1 + j * 2
                let minXY = words.[at]
                let maxXY = words.[at + 1]
                c.Scissors.[int startSlot + j] <-
                    { MinX = int (minXY &&& 0xFFFFu)
                      MinY = int ((minXY >>> 16) &&& 0xFFFFu)
                      MaxX = int (maxXY &&& 0xFFFFu)
                      MaxY = int ((maxXY >>> 16) &&& 0xFFFFu) }
                j <- j + 1
            c.HasScissor <- true
            VIRTIO_GPU_RESP_OK_NODATA

let private execClear (s: VirglState) (c: VirglContext) (words: uint32[]) (p: int) : int =
    let buffers = words.[p]
    let r8 = float32BitsToUnorm8 words.[p + 1]
    let g8 = float32BitsToUnorm8 words.[p + 2]
    let b8 = float32BitsToUnorm8 words.[p + 3]
    let a8 = float32BitsToUnorm8 words.[p + 4]
    let mutable rc = VIRTIO_GPU_RESP_OK_NODATA
    if (buffers &&& PIPE_CLEAR_COLOR) <> 0u then
        let mutable i = 0
        while i < c.NrCbufs && rc = VIRTIO_GPU_RESP_OK_NODATA do
            let bit = 1u <<< (2 + i)
            if (buffers &&& bit) <> 0u then
                let handle = c.CbufHandles.[i]
                if handle <> 0u then
                    let oi = findObjIdx c handle
                    if oi < 0 || c.Objects.[oi].ObjType <> VIRGL_OBJECT_SURFACE then
                        rc <- VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                    else
                        let o = c.Objects.[oi]
                        let ri = findResIdx s o.ResId
                        if ri < 0 || findAttachSlot c o.ResId < 0 then
                            rc <- VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
                        else
                            let res = s.Resources.[ri]
                            let lw, lh, _ = levelDims res o.Level
                            let x0, y0, x1, y1 =
                                if c.HasScissor then
                                    let sc = c.Scissors.[0]
                                    let cx0 = if sc.MinX > 0 then sc.MinX else 0
                                    let cy0 = if sc.MinY > 0 then sc.MinY else 0
                                    let cx1 = if sc.MaxX < lw then sc.MaxX else lw
                                    let cy1 = if sc.MaxY < lh then sc.MaxY else lh
                                    cx0, cy0, cx1, cy1
                                else 0, 0, lw, lh
                            if x0 < x1 && y0 < y1 then
                                let pixel = packPixel o.Format r8 g8 b8 a8
                                let mutable z = o.FirstLayer
                                while z <= o.LastLayer do
                                    let mutable y = y0
                                    while y < y1 do
                                        let mutable x = x0
                                        while x < x1 do
                                            let off = pixelByteOffset res o.Level x y z
                                            writePixelU32 res.Pixels off pixel
                                            x <- x + 1
                                        y <- y + 1
                                    z <- z + 1
            i <- i + 1
    rc

let private execInlineWrite (s: VirglState) (c: VirglContext) (words: uint32[]) (p: int) (len: int) : int =
    let resId = words.[p]
    let level = words.[p + 1]
    let stride = words.[p + 3]
    let layerStride = words.[p + 4]
    let box =
        { X = words.[p + 5]
          Y = words.[p + 6]
          Z = words.[p + 7]
          W = words.[p + 8]
          H = words.[p + 9]
          D = words.[p + 10] }
    let ri = findResIdx s resId
    if ri < 0 || findAttachSlot c resId < 0 then VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    else
        let r = s.Resources.[ri]
        if level > uint32 r.LastLevel then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            let lvl = int level
            let lw, lh, lz = levelDims r lvl
            if not (isBoxInBounds box lw lh lz) then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
            elif box.W = 0u || box.H = 0u || box.D = 0u then VIRTIO_GPU_RESP_OK_NODATA
            else
                let dataWords = len - 11
                let dataBytes = int64 dataWords * 4L
                // Inline data is packed to the box, not to the level.
                let packedRow = uint64 box.W * uint64 (elementBytes r.Target r.Format)
                match computeTransferLayout r.Target r.Format box stride layerStride packedRow (uint64 box.H) dataBytes 0UL with
                | None -> VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                | Some (rowBytes, rowStride, sliceStride, _) ->
                    let bx = int box.X
                    let by = int box.Y
                    let bz = int box.Z
                    let bh = int box.H
                    let bd = int box.D
                    let inlineBuf = Array.zeroCreate<byte> (dataWords * 4)
                    let mutable wi = 0
                    while wi < dataWords do
                        writeU32Le inlineBuf (wi * 4) words.[p + 11 + wi]
                        wi <- wi + 1
                    let mutable z = 0
                    while z < bd do
                        let mutable y = 0
                        while y < bh do
                            let srcOff = int (int64 z * sliceStride + int64 y * rowStride)
                            let dstOff = pixelByteOffset r lvl bx (by + y) (bz + z)
                            copyBytes inlineBuf srcOff r.Pixels dstOff rowBytes
                            y <- y + 1
                        z <- z + 1
                    VIRTIO_GPU_RESP_OK_NODATA

// RESOURCE_COPY_REGION is a raw copy, not a format-converting BLIT. Reject
// overlapping boxes in one subresource rather than partially overwriting it.
let private execCopyRegion (s: VirglState) (c: VirglContext) (words: uint32[]) (p: int) =
    let dstId = words.[p]
    let srcId = words.[p + 5]
    let di = findResIdx s dstId
    let si = findResIdx s srcId
    if di < 0 || si < 0 || findAttachSlot c dstId < 0 || findAttachSlot c srcId < 0 then
        VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    else
        let dst = s.Resources.[di]
        let src = s.Resources.[si]
        let dl = words.[p + 1]
        let sl = words.[p + 6]
        if dl > uint32 dst.LastLevel || sl > uint32 src.LastLevel || src.Format <> dst.Format ||
           src.NrSamples <> dst.NrSamples then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            let box i =
                { X = words.[i]; Y = words.[i + 1]; Z = words.[i + 2]
                  W = words.[p + 10]; H = words.[p + 11]; D = words.[p + 12] }
            let a = box (p + 7)
            let b = box (p + 2)
            let sw, sh, sd = levelDims src (int sl)
            let dw, dh, dd = levelDims dst (int dl)
            if not (isBoxInBounds a sw sh sd && isBoxInBounds b dw dh dd) ||
               a.W = 0u || a.H = 0u || a.D = 0u ||
               (si = di && sl = dl && a.X < b.X + b.W && b.X < a.X + a.W &&
                a.Y < b.Y + b.H && b.Y < a.Y + a.H && a.Z < b.Z + b.D && b.Z < a.Z + a.D) then
                VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
            else
                let row = int a.W * elementBytes src.Target src.Format
                let srcStart = pixelByteOffset src (int sl) (int a.X) (int a.Y) (int a.Z)
                let dstStart = pixelByteOffset dst (int dl) (int b.X) (int b.Y) (int b.Z)
                let srcPitch = sw * elementBytes src.Target src.Format
                let dstPitch = dw * elementBytes dst.Target dst.Format
                for z = 0 to int a.D - 1 do
                    for y = 0 to int a.H - 1 do
                        copyBytes src.Pixels (srcStart + (z * sh + y) * srcPitch)
                                  dst.Pixels (dstStart + (z * dh + y) * dstPitch) row
                VIRTIO_GPU_RESP_OK_NODATA

let private execBlit (s: VirglState) (c: VirglContext) (words: uint32[]) (p: int) : int =
    let s0 = words.[p]
    let scissorMinXY = words.[p + 1]
    let scissorMaxXY = words.[p + 2]
    let dstResId = words.[p + 3]
    let dstLevel = words.[p + 4]
    let dstFmt = int words.[p + 5]
    let dstBox =
        { X = words.[p + 6]
          Y = words.[p + 7]
          Z = words.[p + 8]
          W = words.[p + 9]
          H = words.[p + 10]
          D = words.[p + 11] }
    let srcResId = words.[p + 12]
    let srcLevel = words.[p + 13]
    let srcFmt = int words.[p + 14]
    let srcBox =
        { X = words.[p + 15]
          Y = words.[p + 16]
          Z = words.[p + 17]
          W = words.[p + 18]
          H = words.[p + 19]
          D = words.[p + 20] }
    let dstRi = findResIdx s dstResId
    let srcRi = findResIdx s srcResId
    if dstRi < 0 || srcRi < 0 || findAttachSlot c dstResId < 0 || findAttachSlot c srcResId < 0 then
        VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    elif not (isFormatSupported dstFmt) || not (isFormatSupported srcFmt) then
        VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        let dstR = s.Resources.[dstRi]
        let srcR = s.Resources.[srcRi]
        if dstR.Target = PIPE_BUFFER || srcR.Target = PIPE_BUFFER ||
           dstLevel > uint32 dstR.LastLevel || srcLevel > uint32 srcR.LastLevel then
            VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        else
            let dLvl = int dstLevel
            let sLvl = int srcLevel
            let dlw, dlh, dlz = levelDims dstR dLvl
            let slw, slh, slz = levelDims srcR sLvl
            if not (isBoxInBounds dstBox dlw dlh dlz) || not (isBoxInBounds srcBox slw slh slz) then
                VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
            elif dstBox.W = 0u || dstBox.H = 0u || dstBox.D = 0u || srcBox.W = 0u || srcBox.H = 0u || srcBox.D = 0u then
                VIRTIO_GPU_RESP_OK_NODATA
            else
                let dx0 = int dstBox.X
                let dy0 = int dstBox.Y
                let dz0 = int dstBox.Z
                let dw = int dstBox.W
                let dh = int dstBox.H
                let dd = int dstBox.D
                let sx0 = int srcBox.X
                let sy0 = int srcBox.Y
                let sz0 = int srcBox.Z
                let sw = int srcBox.W
                let sh = int srcBox.H
                let sd = int srcBox.D
                // Clip destination iteration range if blit scissor is enabled
                let scissorOn = (s0 &&& VIRGL_BLIT_S0_SCISSOR_ENABLE) <> 0u
                let mutable clipOk = true
                let mutable rx0 = 0
                let mutable ry0 = 0
                let mutable rx1 = dw
                let mutable ry1 = dh
                if scissorOn then
                    let scMinX = int (scissorMinXY &&& 0xFFFFu)
                    let scMinY = int ((scissorMinXY >>> 16) &&& 0xFFFFu)
                    let scMaxX = int (scissorMaxXY &&& 0xFFFFu)
                    let scMaxY = int ((scissorMaxXY >>> 16) &&& 0xFFFFu)
                    if scMinX > scMaxX || scMinY > scMaxY then
                        clipOk <- false
                    else
                        let cx0 = scMinX - dx0
                        let cy0 = scMinY - dy0
                        let cx1 = scMaxX - dx0
                        let cy1 = scMaxY - dy0
                        if cx0 > rx0 then rx0 <- cx0
                        if cy0 > ry0 then ry0 <- cy0
                        if cx1 < rx1 then rx1 <- cx1
                        if cy1 < ry1 then ry1 <- cy1
                if not clipOk then
                    VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                elif rx0 >= rx1 || ry0 >= ry1 then
                    VIRTIO_GPU_RESP_OK_NODATA
                else
                    let sameSlice = (srcRi = dstRi) && (sLvl = dLvl)
                    let exactScale = (sw = dw) && (sh = dh) && (sd = dd)
                    if sameSlice && exactScale then
                        // Overlap-safe in-place copy without heap allocation.
                        let yRev = dy0 > sy0
                        let xRev = dx0 > sx0
                        let zRev = dz0 > sz0
                        let mutable zi = 0
                        while zi < dd do
                            let z = if zRev then dd - 1 - zi else zi
                            let mutable yi = ry0
                            while yi < ry1 do
                                let y = if yRev then ry1 - 1 - (yi - ry0) else yi
                                let mutable xi = rx0
                                while xi < rx1 do
                                    let x = if xRev then rx1 - 1 - (xi - rx0) else xi
                                    let sOff = pixelByteOffset srcR sLvl (sx0 + x) (sy0 + y) (sz0 + z)
                                    let dOff = pixelByteOffset dstR dLvl (dx0 + x) (dy0 + y) (dz0 + z)
                                    let raw = readPixelU32 srcR.Pixels sOff
                                    writePixelU32 dstR.Pixels dOff (convertPixel srcFmt dstFmt raw)
                                    xi <- xi + 1
                                yi <- yi + 1
                            zi <- zi + 1
                        VIRTIO_GPU_RESP_OK_NODATA
                    elif sameSlice then
                        // Scaled self-blit: snapshot source box (bounded by host quota).
                        let snapBytes = int64 sw * int64 sh * int64 sd * int64 bytesPerPixel
                        if snapBytes > s.Limits.MaxHostBytes then VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY
                        else
                            let snap = Array.zeroCreate<byte> (int snapBytes)
                            let mutable sz = 0
                            while sz < sd do
                                let mutable sy = 0
                                while sy < sh do
                                    let sOff = pixelByteOffset srcR sLvl sx0 (sy0 + sy) (sz0 + sz)
                                    let tOff = ((sz * sh + sy) * sw) * bytesPerPixel
                                    copyBytes srcR.Pixels sOff snap tOff (sw * bytesPerPixel)
                                    sy <- sy + 1
                                sz <- sz + 1
                            let mutable z = 0
                            while z < dd do
                                let szIdx = int (int64 z * int64 sd / int64 dd)
                                let mutable y = ry0
                                while y < ry1 do
                                    let syIdx = int (int64 y * int64 sh / int64 dh)
                                    let mutable x = rx0
                                    while x < rx1 do
                                        let sxIdx = int (int64 x * int64 sw / int64 dw)
                                        let tOff = ((szIdx * sh + syIdx) * sw + sxIdx) * bytesPerPixel
                                        let dOff = pixelByteOffset dstR dLvl (dx0 + x) (dy0 + y) (dz0 + z)
                                        let raw = readPixelU32 snap tOff
                                        writePixelU32 dstR.Pixels dOff (convertPixel srcFmt dstFmt raw)
                                        x <- x + 1
                                    y <- y + 1
                                z <- z + 1
                            VIRTIO_GPU_RESP_OK_NODATA
                    else
                        let mutable z = 0
                        while z < dd do
                            let szIdx = sz0 + int (int64 z * int64 sd / int64 dd)
                            let mutable y = ry0
                            while y < ry1 do
                                let syIdx = sy0 + int (int64 y * int64 sh / int64 dh)
                                let mutable x = rx0
                                while x < rx1 do
                                    let sxIdx = sx0 + int (int64 x * int64 sw / int64 dw)
                                    let sOff = pixelByteOffset srcR sLvl sxIdx syIdx szIdx
                                    let dOff = pixelByteOffset dstR dLvl (dx0 + x) (dy0 + y) (dz0 + z)
                                    let raw = readPixelU32 srcR.Pixels sOff
                                    writePixelU32 dstR.Pixels dOff (convertPixel srcFmt dstFmt raw)
                                    x <- x + 1
                                y <- y + 1
                            z <- z + 1
                        VIRTIO_GPU_RESP_OK_NODATA

let private handleSubmit3D (s: VirglState) (ctxId: uint32) (words: uint32[]) : int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID
    elif int64 words.Length * 4L > int64 s.Limits.MaxCmdBufBytes then VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    else
        let frameRc = validateCommandFraming words
        if frameRc <> VIRTIO_GPU_RESP_OK_NODATA then frameRc
        else
            let c = s.Contexts.[ci]
            let total = words.Length
            let mutable pos = 0
            let mutable rc = VIRTIO_GPU_RESP_OK_NODATA
            while pos < total && rc = VIRTIO_GPU_RESP_OK_NODATA do
                let cmd0 = words.[pos]
                let ccmd = int (cmd0 &&& 0xFFu)
                let objType = int ((cmd0 >>> 8) &&& 0xFFu)
                let len = int ((cmd0 >>> 16) &&& 0xFFFFu)
                let p = pos + 1
                if ccmd = VIRGL_CCMD_NOP then
                    rc <- VIRTIO_GPU_RESP_OK_NODATA
                elif ccmd = VIRGL_CCMD_CREATE_OBJECT then
                    rc <- execCreateObject s c objType words p
                elif ccmd = VIRGL_CCMD_BIND_OBJECT then
                    rc <- execBindObject c objType words.[p]
                elif ccmd = VIRGL_CCMD_DESTROY_OBJECT then
                    rc <- execDestroyObject c words.[p]
                elif ccmd = VIRGL_CCMD_SET_VIEWPORT_STATE then
                    rc <- execSetViewportState c words p len
                elif ccmd = VIRGL_CCMD_SET_FRAMEBUFFER_STATE then
                    rc <- execSetFramebufferState s c words p
                elif ccmd = VIRGL_CCMD_SET_SCISSOR_STATE then
                    rc <- execSetScissorState c words p len
                elif ccmd = VIRGL_CCMD_CLEAR then
                    rc <- execClear s c words p
                elif ccmd = VIRGL_CCMD_RESOURCE_INLINE_WRITE then
                    rc <- execInlineWrite s c words p len
                elif ccmd = VIRGL_CCMD_BLIT then
                    rc <- execBlit s c words p
                elif ccmd = VIRGL_CCMD_RESOURCE_COPY_REGION then
                    rc <- execCopyRegion s c words p
                elif ccmd = VIRGL_CCMD_END_TRANSFERS then
                    c.EndTransfersCount <- c.EndTransfersCount + 1
                    rc <- VIRTIO_GPU_RESP_OK_NODATA
                else
                    rc <- VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                pos <- pos + 1 + len
            rc

// ============================================================================
// Resource id ownership, shared by the 2D and 3D engines of one device
// ============================================================================

type VirglRoute =
    | RouteInvalid // unknown, zero, colliding or doubly owned id
    | Route2D
    | Route3D

let hasResource (s: VirglState) (resId: uint32) : bool = findResIdx s resId >= 0

// Decide which engine serves a command that creates or names a resource at
// wire offset 24. virgl is None when the 3D engine was not negotiated.
let routeResource (cmd: int) (resId: uint32) (owned2D: bool) (virgl: VirglState option) : VirglRoute =
    let enabled3D, owned3D =
        match virgl with
        | Some s -> true, hasResource s resId
        | None -> false, false
    if resId = 0u || (owned2D && owned3D) then RouteInvalid
    elif cmd = VIRTIO_GPU_CMD_RESOURCE_CREATE_2D then
        if owned2D || owned3D then RouteInvalid else Route2D
    elif cmd = VIRTIO_GPU_CMD_RESOURCE_CREATE_3D then
        if owned2D || owned3D || not enabled3D then RouteInvalid else Route3D
    elif cmd = VIRTIO_GPU_CMD_RESOURCE_UNREF
         || cmd = VIRTIO_GPU_CMD_RESOURCE_ATTACH_BACKING
         || cmd = VIRTIO_GPU_CMD_RESOURCE_DETACH_BACKING then
        if owned2D then Route2D
        elif owned3D then Route3D
        else RouteInvalid
    else RouteInvalid

// ============================================================================
// Top-level Virtio-GPU 3D wire dispatcher
// ============================================================================

let private dispatchControl (s: VirglState) (req: byte[]) (dma: VirglDma option) : byte[] =
    match decodeCtrlHdr req 0 with
    | None ->
        let out = Array.zeroCreate<byte> VIRTIO_GPU_HDR_SIZE
        writeU32Le out 0 (uint32 VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER)
        out
    | Some hdr ->
        let cmd = int hdr.Type
        if cmd = VIRTIO_GPU_CMD_GET_CAPSET_INFO && req.Length >= VIRTIO_GPU_GET_CAPSET_INFO_SIZE then
            let idx = readU32Le req 24
            match capsetInfoAt idx with
            | None -> makeRespHdr hdr VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER 0
            | Some info ->
                let out = makeRespHdr hdr VIRTIO_GPU_RESP_OK_CAPSET_INFO 16
                writeU32Le out 24 info.CapsetId
                writeU32Le out 28 info.MaxVersion
                writeU32Le out 32 info.MaxSize
                writeU32Le out 36 0u
                out
        elif cmd = VIRTIO_GPU_CMD_GET_CAPSET && req.Length >= VIRTIO_GPU_GET_CAPSET_SIZE then
            let capsetId = readU32Le req 24
            let version = readU32Le req 28
            match capsetPayload (stateProfile s) capsetId version with
            | None -> makeRespHdr hdr VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER 0
            | Some payload ->
                let out = makeRespHdr hdr VIRTIO_GPU_RESP_OK_CAPSET payload.Length
                copyBytes payload 0 out VIRTIO_GPU_HDR_SIZE payload.Length
                out
        elif cmd = VIRTIO_GPU_CMD_CTX_CREATE && req.Length >= VIRTIO_GPU_CTX_CREATE_SIZE then
            let nlen = readU32Le req 24
            let contextInit = readU32Le req 28
            if nlen > uint32 VIRTIO_GPU_MAX_DEBUG_NAME then
                makeRespHdr hdr VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER 0
            else
                let name = bytesToAsciiString req 32 (int nlen)
                let rc = handleCtxCreate s hdr.CtxId contextInit name
                makeRespHdr hdr rc 0
        elif cmd = VIRTIO_GPU_CMD_CTX_DESTROY && req.Length >= VIRTIO_GPU_CTX_DESTROY_SIZE then
            let rc = handleCtxDestroy s hdr.CtxId
            makeRespHdr hdr rc 0
        elif cmd = VIRTIO_GPU_CMD_CTX_ATTACH_RESOURCE && req.Length >= VIRTIO_GPU_CTX_RESOURCE_SIZE then
            let resId = readU32Le req 24
            let rc = handleCtxAttachResource s hdr.CtxId resId
            makeRespHdr hdr rc 0
        elif cmd = VIRTIO_GPU_CMD_CTX_DETACH_RESOURCE && req.Length >= VIRTIO_GPU_CTX_RESOURCE_SIZE then
            let resId = readU32Le req 24
            let rc = handleCtxDetachResource s hdr.CtxId resId
            makeRespHdr hdr rc 0
        elif cmd = VIRTIO_GPU_CMD_RESOURCE_CREATE_3D && req.Length >= VIRTIO_GPU_RESOURCE_CREATE_3D_SIZE then
            let resId = readU32Le req 24
            let target = readU32Le req 28
            let format = readU32Le req 32
            let bind = readU32Le req 36
            let w = readU32Le req 40
            let h = readU32Le req 44
            let d = readU32Le req 48
            let arraySize = readU32Le req 52
            let lastLevel = readU32Le req 56
            let nrSamples = readU32Le req 60
            let flags = readU32Le req 64
            let sharedResources, sharedBytes =
                match dma with
                | Some d -> d.SharedResources, d.SharedBytes
                | None -> 0, 0L
            let rc =
                handleResourceCreate3D
                    s resId target format bind w h d arraySize lastLevel nrSamples flags sharedResources sharedBytes
            makeRespHdr hdr rc 0
        elif cmd = VIRTIO_GPU_CMD_RESOURCE_ATTACH_BACKING && req.Length >= VIRTIO_GPU_ATTACH_BACKING_HDR_SIZE then
            match dma with
            | None -> makeRespHdr hdr VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER 0
            | Some access ->
                let rc = attachBacking s req access
                makeRespHdr hdr rc 0
        elif cmd = VIRTIO_GPU_CMD_RESOURCE_DETACH_BACKING && req.Length >= VIRTIO_GPU_DETACH_BACKING_SIZE then
            let rc = detachBacking s (readU32Le req 24)
            makeRespHdr hdr rc 0
        elif cmd = VIRTIO_GPU_CMD_RESOURCE_UNREF && req.Length >= VIRTIO_GPU_RESOURCE_UNREF_SIZE then
            let resId = readU32Le req 24
            let rc = handleResourceUnref s resId
            makeRespHdr hdr rc 0
        elif (cmd = VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D || cmd = VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D)
             && req.Length >= VIRTIO_GPU_TRANSFER_3D_SIZE then
            match dma with
            | None -> makeRespHdr hdr VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER 0
            | Some access ->
                let box =
                    { X = readU32Le req 24
                      Y = readU32Le req 28
                      Z = readU32Le req 32
                      W = readU32Le req 36
                      H = readU32Le req 40
                      D = readU32Le req 44 }
                let offset = readU64Le req 48
                let resId = readU32Le req 56
                let level = readU32Le req 60
                let stride = readU32Le req 64
                let layerStride = readU32Le req 68
                let toHost = cmd = VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D
                let rc = transfer3D s access toHost hdr.CtxId resId level box offset stride layerStride
                makeRespHdr hdr rc 0
        elif cmd = VIRTIO_GPU_CMD_SUBMIT_3D && req.Length >= VIRTIO_GPU_SUBMIT_3D_HDR_SIZE then
            let size = readU32Le req 24
            let avail = uint64 (req.Length - VIRTIO_GPU_SUBMIT_3D_HDR_SIZE)
            let delegated = isDelegated s
            if (size &&& 3u) <> 0u || uint64 size > avail || uint64 size > uint64 s.Limits.MaxCmdBufBytes
               || (delegated && (size = 0u || uint64 size <> avail)) then
                makeRespHdr hdr VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER 0
            elif delegated then
                let rc = workerSubmit s hdr.CtxId req
                makeRespHdr hdr rc 0
            else
                let wordCount = int (size >>> 2)
                let words = Array.zeroCreate<uint32> wordCount
                let mutable i = 0
                while i < wordCount do
                    words.[i] <- readU32Le req (VIRTIO_GPU_SUBMIT_3D_HDR_SIZE + i * 4)
                    i <- i + 1
                let rc = handleSubmit3D s hdr.CtxId words
                makeRespHdr hdr rc 0
        else
            makeRespHdr hdr VIRTIO_GPU_RESP_ERR_UNSPEC 0

// A fenced delegated response also names the request's context, errors included.
// makeRespHdr already echoes the fence; ring indices are never negotiated.
let private delegatedResp (req: VirglCtrlHdr) (resp: byte[]) : byte[] =
    if (req.Flags &&& VIRTIO_GPU_FLAG_FENCE) <> 0u then writeU32Le resp 16 req.CtxId
    resp

// The one entry for guest commands. A delegated state runs one at a time, to
// its end, and never falls back to the local engine.
let processControl (s: VirglState) (req: byte[]) (dma: VirglDma option) : byte[] =
    match s.Delegate with
    | None -> dispatchControl s req dma
    | Some d ->
        match decodeCtrlHdr req 0 with
        | None -> dispatchControl s req dma // refuses the short header
        | Some hdr ->
            let resp =
                if d.Retired || d.Busy then makeRespHdr hdr VIRTIO_GPU_RESP_ERR_UNSPEC 0
                elif hdr.Flags > VIRTIO_GPU_FLAG_FENCE || hdr.RingIdx <> 0uy then
                    makeRespHdr hdr VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER 0
                else
                    d.Busy <- true
                    let answer = dispatchControl s req dma
                    d.Busy <- false
                    if d.Retired then makeRespHdr hdr VIRTIO_GPU_RESP_ERR_UNSPEC 0 else answer
            delegatedResp hdr resp

// Export the last render of an attached texture as a broker lease. Later calls
// return the same lease until a draw replaces it; a write leaves none to give.
let presentDelegated (s: VirglState) (ctxId: uint32) (resId: uint32) : uint32 option =
    match s.Delegate with
    | None -> None
    | Some d ->
        if d.Retired || d.Busy then None
        else
            let found, ci, ri = requireCtxAndAttachedRes s ctxId resId
            if found <> VIRTIO_GPU_RESP_OK_NODATA || not s.Resources.[ri].Rendered then None
            else
                let r = s.Resources.[ri]
                if r.Lease = 0u then
                    d.Busy <- true
                    // The worker can still READ an exported image, so a dirty shadow
                    // stays dirty until something needs its pixels.
                    let rc, reply =
                        workerCall s s.Contexts.[ci].WorkerCtx VGW_PRESENT resId r.Gen (Array.zeroCreate<byte> VGW_HDR_SIZE) 12
                    if rc = VIRTIO_GPU_RESP_OK_NODATA then
                        let lease = readU32Le reply VGW_REPLY_SIZE
                        if lease = 0u || lease > 0x7FFFFFFFu
                           || readU32Le reply (VGW_REPLY_SIZE + 4) <> uint32 r.Width
                           || readU32Le reply (VGW_REPLY_SIZE + 8) <> uint32 r.Height then retireDelegated s
                        else r.Lease <- lease
                    d.Busy <- false
                // Retirement cleared the lease with the resource.
                if r.Lease = 0u then None else Some r.Lease

// The virtio format of a DRM fourcc which may be exported, or 0.
let private exportFormat (fourcc: uint32) : int =
    if fourcc = 0x34324241u then VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM // AB24
    elif fourcc = 0x34324258u then VIRTIO_GPU_FORMAT_R8G8B8X8_UNORM // XB24
    elif fourcc = 0x34325241u then VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM // AR24
    elif fourcc = 0x34325258u then VIRTIO_GPU_FORMAT_B8G8R8X8_UNORM // XR24
    else 0

let private exportFormatMatches (resFmt: int) (fourcc: uint32) : bool =
    let want = exportFormat fourcc
    want <> 0 && (
        resFmt = want
        || (want = VIRTIO_GPU_FORMAT_R8G8B8X8_UNORM && resFmt = VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM)
        || (want = VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM && resFmt = VIRTIO_GPU_FORMAT_R8G8B8X8_UNORM))

// The generation of a render target with this shape. In multi-window Waydroid
// mode, HWC may import a gralloc dmabuf before the app context attaches or after
// a previous context detached; accept any valid 2D render-target resource so the
// Wayland dmabuf stream stays alive and exportLease presents once rendered.
let exportGeneration (s: VirglState) (id: uint32) (width: int) (height: int) (fourcc: uint32) : uint32 option =
    match s.Delegate with
    | None -> None
    | Some d ->
        if d.Retired || d.Busy then None
        else
            let ri = findResIdx s id
            if ri < 0 then None
            else
                let r = s.Resources.[ri]
                if r.Target = PIPE_TEXTURE_2D && (r.Bind &&& 2u) <> 0u
                   && r.Width = width && r.Height = height && exportFormatMatches r.Format fourcc then
                    Some (if r.Gen <> 0u then r.Gen else 1u)
                else None

// Diagnostic snapshot for a refused export query (bounded in hv_gpu.fs).
let exportRefusalDiag (s: VirglState) (id: uint32) : struct (int * uint32 * int * int * uint32 * int * int * int) =
    let ri = findResIdx s id
    if ri < 0 then struct (-1, 0u, -1, 0, 0u, 0, 0, 0)
    else
        let r = s.Resources.[ri]
        struct (ri, r.Gen, findUserIdx s (-1) id, r.Target, r.Bind, r.Width, r.Height, r.Format)

// Render sequence stamped at SUBMIT_3D render time for monotonic swapchain presentation.
let exportRenderSeq (s: VirglState) (id: uint32) : uint32 =
    let ri = findResIdx s id
    if ri < 0 then 0u else s.Resources.[ri].RenderSeq

// Lease the latest render of a valid resource through whichever live context
// has it attached now. Returns None (non-fatal skip) if not yet rendered/attached.
let exportLease
    (s: VirglState) (id: uint32) (width: int) (height: int) (fourcc: uint32) (generation: uint32) : uint32 option =
    if generation = 0u then None
    else
        match exportGeneration s id width height fourcc with
        | None -> None
        | Some _ ->
            let ui = findUserIdx s (-1) id
            if ui >= 0 then presentDelegated s s.Contexts.[ui].CtxId id
            else
                let ri = findResIdx s id
                if ri < 0 || s.Resources.[ri].DeferredDetachCtx = 0u || not s.Resources.[ri].Rendered then None
                else
                    // Still live on the worker via deferred detach; present directly through that worker context!
                    let r = s.Resources.[ri]
                    match s.Delegate with
                    | None -> None
                    | Some d ->
                        if d.Retired || d.Busy then None
                        else
                            if r.Lease = 0u then
                                d.Busy <- true
                                let rc, reply =
                                    workerCall s r.DeferredDetachCtx VGW_PRESENT id r.Gen (Array.zeroCreate<byte> VGW_HDR_SIZE) 12
                                if rc = VIRTIO_GPU_RESP_OK_NODATA then
                                    let lease = readU32Le reply VGW_REPLY_SIZE
                                    if lease = 0u || lease > 0x7FFFFFFFu
                                       || readU32Le reply (VGW_REPLY_SIZE + 4) <> uint32 r.Width
                                       || readU32Le reply (VGW_REPLY_SIZE + 8) <> uint32 r.Height then retireDelegated s
                                    else r.Lease <- lease
                                d.Busy <- false
                            if r.Lease = 0u then None else Some r.Lease

// ============================================================================
// Read-only inspection helpers
// ============================================================================

let activeContextCount (s: VirglState) : int = s.ActiveContexts
let activeResourceCount (s: VirglState) : int = s.ActiveResources
let hostBytesUsed (s: VirglState) : int64 = s.HostBytes // pixels plus backing metadata

// For logs only: the epoch and worker name of a live delegated context, or zeros.
let workerIdentity (s: VirglState) (guestCtx: uint32) : uint32 * uint32 =
    match s.Delegate with
    | None -> 0u, 0u
    | Some d ->
        let ci = findCtxIdx s guestCtx
        if ci < 0 then 0u, 0u else d.Epoch, s.Contexts.[ci].WorkerCtx

let isResourceAttachedToContext (s: VirglState) (ctxId: uint32) (resId: uint32) : bool =
    let ci = findCtxIdx s ctxId
    if ci < 0 then false else findAttachSlot s.Contexts.[ci] resId >= 0

let contextAttachmentCount (s: VirglState) (ctxId: uint32) : int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then 0
    else
        let att = s.Contexts.[ci].Attached
        let mutable count = 0
        let mutable i = 0
        while i < att.Length do
            if att.[i] <> 0u then count <- count + 1
            i <- i + 1
        count

let contextObjectCount (s: VirglState) (ctxId: uint32) : int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then 0
    else
        let objs = s.Contexts.[ci].Objects
        let mutable count = 0
        let mutable i = 0
        while i < objs.Length do
            if objs.[i].InUse then count <- count + 1
            i <- i + 1
        count

let contextBoundObject (s: VirglState) (ctxId: uint32) (objType: int) : uint32 =
    let ci = findCtxIdx s ctxId
    if ci < 0 || objType < 0 || objType > VIRGL_OBJECT_MAX then 0u
    else s.Contexts.[ci].BoundObjects.[objType]

let contextEndTransfersCount (s: VirglState) (ctxId: uint32) : int =
    let ci = findCtxIdx s ctxId
    if ci < 0 then 0 else s.Contexts.[ci].EndTransfersCount

let contextHasScissor (s: VirglState) (ctxId: uint32) : bool =
    let ci = findCtxIdx s ctxId
    if ci < 0 then false else s.Contexts.[ci].HasScissor

let contextScissor (s: VirglState) (ctxId: uint32) (slot: int) : VirglScissor option =
    let ci = findCtxIdx s ctxId
    if ci < 0 || slot < 0 || slot >= VIRGL_MAX_VIEWPORTS then None
    else Some s.Contexts.[ci].Scissors.[slot]

let contextViewport (s: VirglState) (ctxId: uint32) (slot: int) : VirglViewport option =
    let ci = findCtxIdx s ctxId
    if ci < 0 || slot < 0 || slot >= VIRGL_MAX_VIEWPORTS then None
    else Some s.Contexts.[ci].Viewports.[slot]

let readPixelRaw (s: VirglState) (resId: uint32) (level: int) (x: int) (y: int) (z: int) : uint32 option =
    let ri = findResIdx s resId
    if ri < 0 then None
    else
        let r = s.Resources.[ri]
        if r.Target = PIPE_BUFFER || isPrivateDepth r.Format || level < 0 || level > r.LastLevel then None
        else
            let lw, lh, lz = levelDims r level
            if x < 0 || y < 0 || z < 0 || x >= lw || y >= lh || z >= lz then None
            else Some (readPixelU32 r.Pixels (pixelByteOffset r level x y z))
