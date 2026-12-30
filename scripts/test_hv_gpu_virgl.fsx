#load "../services/virtualization/hv_gpu_virgl.fs"

open HvGpuVirgl

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %A, got %A)" name expected actual

let readU32Le (buf: byte[]) (off: int) : uint32 =
    (uint32 buf.[off])
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let readU64Le (buf: byte[]) (off: int) : uint64 =
    uint64 (readU32Le buf off) ||| (uint64 (readU32Le buf (off + 4)) <<< 32)

let writeU32Le (dst: byte[]) (off: int) (v: uint32) =
    dst.[off] <- byte (v &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let respCode (resp: byte[]) : int = int (readU32Le resp 0)
let respFlags (resp: byte[]) : uint32 = readU32Le resp 4
let respFence (resp: byte[]) : uint64 = readU64Le resp 8

let f32Bits (v: float32) : uint32 = System.BitConverter.SingleToUInt32Bits(v)

let mkBox x y z w h d : VirglBox =
    { X = uint32 x; Y = uint32 y; Z = uint32 z; W = uint32 w; H = uint32 h; D = uint32 d }

let mkCreateSurface (handle: uint32) (resId: uint32) (fmt: int) (level: uint32) (firstLayer: int) (lastLayer: int) : uint32[] =
    [| virglCmd0 5 VIRGL_OBJECT_SURFACE VIRGL_CCMD_CREATE_OBJECT
       handle
       resId
       uint32 fmt
       level
       uint32 ((lastLayer <<< 16) ||| (firstLayer &&& 0xFFFF)) |]

let mkSetFb (zsbuf: uint32) (cbufs: uint32[]) : uint32[] =
    let out = Array.zeroCreate<uint32> (3 + cbufs.Length)
    out.[0] <- virglCmd0 (2 + cbufs.Length) 0 VIRGL_CCMD_SET_FRAMEBUFFER_STATE
    out.[1] <- uint32 cbufs.Length
    out.[2] <- zsbuf
    for i = 0 to cbufs.Length - 1 do out.[3 + i] <- cbufs.[i]
    out

let mkScissor (slot: uint32) (minX: int) (minY: int) (maxX: int) (maxY: int) : uint32[] =
    [| virglCmd0 3 0 VIRGL_CCMD_SET_SCISSOR_STATE
       slot
       uint32 (((minY &&& 0xFFFF) <<< 16) ||| (minX &&& 0xFFFF))
       uint32 (((maxY &&& 0xFFFF) <<< 16) ||| (maxX &&& 0xFFFF)) |]

let mkClear (buffers: uint32) (r: float32) (g: float32) (b: float32) (a: float32) : uint32[] =
    [| virglCmd0 8 0 VIRGL_CCMD_CLEAR
       buffers
       f32Bits r
       f32Bits g
       f32Bits b
       f32Bits a
       0u
       0u
       0u |]

let mkInlineWrite (resId: uint32) (level: uint32) (stride: uint32) (layerStride: uint32) (b: VirglBox) (pixels: uint32[]) : uint32[] =
    let out = Array.zeroCreate<uint32> (12 + pixels.Length)
    out.[0] <- virglCmd0 (11 + pixels.Length) 0 VIRGL_CCMD_RESOURCE_INLINE_WRITE
    out.[1] <- resId
    out.[2] <- level
    out.[3] <- 0u
    out.[4] <- stride
    out.[5] <- layerStride
    out.[6] <- b.X
    out.[7] <- b.Y
    out.[8] <- b.Z
    out.[9] <- b.W
    out.[10] <- b.H
    out.[11] <- b.D
    for i = 0 to pixels.Length - 1 do out.[12 + i] <- pixels.[i]
    out

let mkBlit (s0: uint32) (scMinX: int) (scMinY: int) (scMaxX: int) (scMaxY: int)
           (dstRes: uint32) (dstLvl: uint32) (dstFmt: int) (dstBox: VirglBox)
           (srcRes: uint32) (srcLvl: uint32) (srcFmt: int) (srcBox: VirglBox) : uint32[] =
    [| virglCmd0 21 0 VIRGL_CCMD_BLIT
       s0
       uint32 (((scMinY &&& 0xFFFF) <<< 16) ||| (scMinX &&& 0xFFFF))
       uint32 (((scMaxY &&& 0xFFFF) <<< 16) ||| (scMaxX &&& 0xFFFF))
       dstRes; dstLvl; uint32 dstFmt
       dstBox.X; dstBox.Y; dstBox.Z; dstBox.W; dstBox.H; dstBox.D
       srcRes; srcLvl; uint32 srcFmt
       srcBox.X; srcBox.Y; srcBox.Z; srcBox.W; srcBox.H; srcBox.D |]

let concatWords (parts: uint32[] list) : uint32[] =
    let mutable n = 0
    for p in parts do n <- n + p.Length
    let out = Array.zeroCreate<uint32> n
    let mutable pos = 0
    for p in parts do
        for i = 0 to p.Length - 1 do
            out.[pos] <- p.[i]
            pos <- pos + 1
    out

let create2D (s: VirglState) (resId: uint32) (fmt: int) (w: int) (h: int) : int =
    let req = encodeResourceCreate3D resId (uint32 PIPE_TEXTURE_2D) (uint32 fmt) 0x1Fu (uint32 w) (uint32 h) 1u 1u 0u 0u 0u 0UL
    respCode (processControl s req None)

// Guest RAM is the byte array at guestBase; anything else is not DMA-accessible.
let guestBase = 0x100000L

let guestDma (guest: byte[]) : VirglDma =
    let inside (address: int64) (length: int64) =
        address >= guestBase && length > 0L && length <= int64 guest.Length - (address - guestBase)
    { Check = inside
      Transfer = fun toHost pixels walk ->
          let valid address offset count =
              count > 0 && offset >= 0 && offset <= pixels.Length - count && inside address (int64 count)
          let copy address offset count =
              let at = int (address - guestBase)
              if toHost then System.Array.Copy(guest, at, pixels, offset, count)
              else System.Array.Copy(pixels, offset, guest, at, count)
              true
          walk valid && walk copy
      SharedResources = 0
      SharedBytes = 0L }

// Attach guest as a two-entry backing over the wire, run one transfer through
// the dispatcher, detach over the wire. The odd split lands inside a texel.
let transferWith (s: VirglState) (req: byte[]) (guest: byte[]) : byte[] =
    let resId = readU32Le req 56
    let dma = Some (guestDma guest)
    let split = guest.Length / 2 ||| 1
    let pairs = [| guestBase; int64 split; guestBase + int64 split; int64 (guest.Length - split) |]
    let attached = respCode (processControl s (encodeResourceAttachBacking resId pairs 0UL) dma)
    if attached <> VIRTIO_GPU_RESP_OK_NODATA then failwith (sprintf "attach backing failed with rc=0x%X" attached)
    let resp = processControl s req dma
    let detached = respCode (processControl s (encodeResourceDetachBacking resId 0UL) dma)
    if detached <> VIRTIO_GPU_RESP_OK_NODATA then failwith (sprintf "detach backing failed with rc=0x%X" detached)
    resp

let readback2D (s: VirglState) (ctxId: uint32) (resId: uint32) (w: int) (h: int) : uint32[] =
    let buf = Array.zeroCreate<byte> (w * h * 4)
    let req = encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D ctxId (mkBox 0 0 0 w h 1) 0UL resId 0u 0u 0u 0UL
    let rc = respCode (transferWith s req buf)
    if rc <> VIRTIO_GPU_RESP_OK_NODATA then
        failwith (sprintf "readback2D failed with rc=0x%X" rc)
    let out = Array.zeroCreate<uint32> (w * h)
    for i = 0 to w * h - 1 do out.[i] <- readU32Le buf (i * 4)
    out

// ============================================================================
// 1. Constants & Wire Header Codecs
// ============================================================================

checkEq "VIRTIO_GPU_F_VIRGL" 1UL VIRTIO_GPU_F_VIRGL
checkEq "VIRTIO_GPU_HDR_SIZE" 24 VIRTIO_GPU_HDR_SIZE
checkEq "CMD_RESOURCE_UNREF" 0x0102 VIRTIO_GPU_CMD_RESOURCE_UNREF
checkEq "CMD_GET_CAPSET_INFO" 0x0108 VIRTIO_GPU_CMD_GET_CAPSET_INFO
checkEq "CMD_GET_CAPSET" 0x0109 VIRTIO_GPU_CMD_GET_CAPSET
checkEq "CMD_CTX_CREATE" 0x0200 VIRTIO_GPU_CMD_CTX_CREATE
checkEq "CMD_CTX_DESTROY" 0x0201 VIRTIO_GPU_CMD_CTX_DESTROY
checkEq "CMD_CTX_ATTACH_RESOURCE" 0x0202 VIRTIO_GPU_CMD_CTX_ATTACH_RESOURCE
checkEq "CMD_CTX_DETACH_RESOURCE" 0x0203 VIRTIO_GPU_CMD_CTX_DETACH_RESOURCE
checkEq "CMD_RESOURCE_CREATE_3D" 0x0204 VIRTIO_GPU_CMD_RESOURCE_CREATE_3D
checkEq "CMD_TRANSFER_TO_HOST_3D" 0x0205 VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D
checkEq "CMD_TRANSFER_FROM_HOST_3D" 0x0206 VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D
checkEq "CMD_SUBMIT_3D" 0x0207 VIRTIO_GPU_CMD_SUBMIT_3D
checkEq "RESP_OK_NODATA" 0x1100 VIRTIO_GPU_RESP_OK_NODATA
checkEq "RESP_ERR_UNSPEC" 0x1200 VIRTIO_GPU_RESP_ERR_UNSPEC
checkEq "RESP_ERR_OOM" 0x1201 VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY
checkEq "RESP_ERR_INVALID_RESOURCE" 0x1203 VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
checkEq "RESP_ERR_INVALID_CONTEXT" 0x1204 VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID
checkEq "RESP_ERR_INVALID_PARAM" 0x1205 VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER

// Verify Virgl3D command opcodes match upstream virglrenderer/src/virgl_protocol.h
checkEq "CCMD_NOP" 0 VIRGL_CCMD_NOP
checkEq "CCMD_CREATE_OBJECT" 1 VIRGL_CCMD_CREATE_OBJECT
checkEq "CCMD_BIND_OBJECT" 2 VIRGL_CCMD_BIND_OBJECT
checkEq "CCMD_DESTROY_OBJECT" 3 VIRGL_CCMD_DESTROY_OBJECT
checkEq "CCMD_SET_VIEWPORT_STATE" 4 VIRGL_CCMD_SET_VIEWPORT_STATE
checkEq "CCMD_SET_FRAMEBUFFER_STATE" 5 VIRGL_CCMD_SET_FRAMEBUFFER_STATE
checkEq "CCMD_SET_VERTEX_BUFFERS" 6 VIRGL_CCMD_SET_VERTEX_BUFFERS
checkEq "CCMD_CLEAR" 7 VIRGL_CCMD_CLEAR
checkEq "CCMD_DRAW_VBO" 8 VIRGL_CCMD_DRAW_VBO
checkEq "CCMD_RESOURCE_INLINE_WRITE" 9 VIRGL_CCMD_RESOURCE_INLINE_WRITE
checkEq "CCMD_SET_SAMPLER_VIEWS" 10 VIRGL_CCMD_SET_SAMPLER_VIEWS
checkEq "CCMD_SET_INDEX_BUFFER" 11 VIRGL_CCMD_SET_INDEX_BUFFER
checkEq "CCMD_SET_CONSTANT_BUFFER" 12 VIRGL_CCMD_SET_CONSTANT_BUFFER
checkEq "CCMD_SET_STENCIL_REF" 13 VIRGL_CCMD_SET_STENCIL_REF
checkEq "CCMD_SET_BLEND_COLOR" 14 VIRGL_CCMD_SET_BLEND_COLOR
checkEq "CCMD_SET_SCISSOR_STATE" 15 VIRGL_CCMD_SET_SCISSOR_STATE
checkEq "CCMD_BLIT" 16 VIRGL_CCMD_BLIT
checkEq "CCMD_RESOURCE_COPY_REGION" 17 VIRGL_CCMD_RESOURCE_COPY_REGION
checkEq "CCMD_BIND_SAMPLER_STATES" 18 VIRGL_CCMD_BIND_SAMPLER_STATES
checkEq "CCMD_SET_UNIFORM_BUFFER" 27 VIRGL_CCMD_SET_UNIFORM_BUFFER
checkEq "CCMD_BIND_SHADER" 31 VIRGL_CCMD_BIND_SHADER
checkEq "CCMD_SET_SHADER_BUFFERS" 34 VIRGL_CCMD_SET_SHADER_BUFFERS
checkEq "CCMD_LAUNCH_GRID" 37 VIRGL_CCMD_LAUNCH_GRID
checkEq "CCMD_END_TRANSFERS" 44 VIRGL_CCMD_END_TRANSFERS

let hdrIn = { Type = 0x0207u; Flags = 1u; FenceId = 0x123456789ABCDEF0UL; CtxId = 7u; RingIdx = 3uy }
let hdrBuf = Array.zeroCreate<byte> 28
check "encodeCtrlHdr ok" (encodeCtrlHdr hdrIn hdrBuf 4)
checkEq "decodeCtrlHdr roundtrip" (Some hdrIn) (decodeCtrlHdr hdrBuf 4)
check "encodeCtrlHdr short fails" (not (encodeCtrlHdr hdrIn hdrBuf 10))
checkEq "decodeCtrlHdr short None" None (decodeCtrlHdr hdrBuf 10)
checkEq "truncated control req" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl (createState ()) [| 1uy; 2uy |] None))

// ============================================================================
// 2. GET_CAPSET_INFO & GET_CAPSET
// ============================================================================

let sCap = createState ()
let ci0 = processControl sCap (encodeGetCapsetInfo 0u 42UL) None
checkEq "capset_info[0] len" 40 ci0.Length
checkEq "capset_info[0] rc" VIRTIO_GPU_RESP_OK_CAPSET_INFO (respCode ci0)
checkEq "capset_info[0] fence flag" 1u (respFlags ci0)
checkEq "capset_info[0] fence id" 42UL (respFence ci0)
checkEq "capset_info[0] id=virgl" 1u (readU32Le ci0 24)
checkEq "capset_info[0] max_version=1" 1u (readU32Le ci0 28)
checkEq "capset_info[0] max_size=308" 308u (readU32Le ci0 32)

let ci1 = processControl sCap (encodeGetCapsetInfo 1u 0UL) None
checkEq "capset_info[1] rc" VIRTIO_GPU_RESP_OK_CAPSET_INFO (respCode ci1)
checkEq "capset_info[1] no fence" 0u (respFlags ci1)
checkEq "capset_info[1] fence zero" 0UL (respFence ci1)
checkEq "capset_info[1] id=virgl2" 2u (readU32Le ci1 24)
checkEq "capset_info[1] max_version=2" 2u (readU32Le ci1 28)
checkEq "capset_info[1] max_size=1408" 1408u (readU32Le ci1 32)

checkEq "capset_info[2] invalid" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sCap (encodeGetCapsetInfo 2u 0UL) None))

// Every word not listed must be zero. Offsets are bytes into the caps struct,
// which follows the 24-byte control header.
let checkCapsWords (name: string) (size: int) (words: (int * uint32) list) (resp: byte[]) =
    checkEq (name + " len") (24 + size) resp.Length
    if resp.Length = 24 + size then
        let expected = Map.ofList words
        for at in 0 .. 4 .. size - 4 do
            let want = match Map.tryFind at expected with Some v -> v | None -> 0u
            checkEq (sprintf "%s word at %d" name at) want (readU32Le resp (24 + at))

// Formats 1 and 2 are word 0 bits 1..2, 67 is word 2 bit 3, 134 is word 4 bit 6.
let capsColorMask (off: int) : (int * uint32) list = [ off, 0x6u; off + 8, 0x8u; off + 16, 0x40u ]

let capsV1Words (capsetId: uint32) : (int * uint32) list =
    [ 0, capsetId ]
    @ capsColorMask 4 // sampler
    @ capsColorMask 68 // render; depth/stencil at 132 is empty
    @ [ 196, 0x80000000u // vertex: R32G32B32A32_FLOAT (31)
        204, 0x8u // vertex: R8G8B8A8_UNORM (67)
        264, 120u // glsl_level
        280, 1u // max_render_targets
        284, 1u // max_samples
        288, 0x10u // prim_mask: triangle list
        300, 1u ] // max_viewports; max_uniform_blocks at 296 is zero

let capsV2Words : (int * uint32) list =
    capsV1Words 2u
    @ [ for at in 308 .. 4 .. 336 -> at, 0x3F800000u ] // point and line limits
    @ [ 352, 16u // max_vertex_outputs
        356, 16u // max_vertex_attribs
        384, 16u // uniform_buffer_offset_alignment
        428, 2048u // max_vertex_attrib_stride
        484, 1024u // max_texture_2d_size
        556, 15u ] // host_feature_check_version
    @ capsColorMask 560 // readback; scanout at 624 is empty
    @ [ 696, 0x20544252u // "RBT "
        700, 0x646E6552u // "Rend"
        704, 0x312F7265u // "er/1"
        760, 0x3F800000u // max_anisotropy
        764, 1u ] // max_texture_samplers; max_const_buffer_size at 832 is zero

let cs1 = processControl sCap (encodeGetCapset 1u 1u 99UL) None
checkEq "get_capset virgl v1 rc" VIRTIO_GPU_RESP_OK_CAPSET (respCode cs1)
checkEq "get_capset virgl v1 fence flag" 1u (respFlags cs1)
checkEq "get_capset virgl v1 fence" 99UL (respFence cs1)
checkCapsWords "get_capset virgl v1" 308 (capsV1Words 1u) cs1
checkEq "get_capset virgl v1 max_uniform_blocks" 0u (readU32Le cs1 (24 + 296))

let cs2 = processControl sCap (encodeGetCapset 2u 2u 0UL) None
checkEq "get_capset virgl2 v2 rc" VIRTIO_GPU_RESP_OK_CAPSET (respCode cs2)
checkEq "get_capset virgl2 v2 no fence" 0u (respFlags cs2)
checkCapsWords "get_capset virgl2 v2" 1408 capsV2Words cs2
checkEq "get_capset virgl2 v2 capability_bits" 0u (readU32Le cs2 (24 + 392))
checkEq "get_capset virgl2 v2 max_uniform_blocks" 0u (readU32Le cs2 (24 + 296))
checkEq "get_capset virgl2 v2 fragment max_const_buffer_size" 0u (readU32Le cs2 (24 + 836))
for stage in [ 0; 2; 3; 4; 5 ] do
    checkEq (sprintf "get_capset virgl2 v2 stage %d max_const_buffer_size" stage) 0u (readU32Le cs2 (24 + 832 + stage * 4))
checkEq "get_capset virgl2 v2 max_uniform_block_size" 0u (readU32Le cs2 (24 + 1372))
checkEq "get_capset virgl2 v2 capability_bits_v2" 0u (readU32Le cs2 (24 + 688))

// Mesa's DRM winsys requests version 0; any accepted version returns the full struct.
check "get_capset virgl v0 full" (processControl sCap (encodeGetCapset 1u 0u 99UL) None = cs1)
check "get_capset virgl2 v0 full" (processControl sCap (encodeGetCapset 2u 0u 0UL) None = cs2)
check "get_capset virgl2 v1 full" (processControl sCap (encodeGetCapset 2u 1u 0UL) None = cs2)

checkEq "get_capset virgl v2 bad" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sCap (encodeGetCapset 1u 2u 0UL) None))
checkEq "get_capset virgl2 v3 bad" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sCap (encodeGetCapset 2u 3u 0UL) None))
checkEq "get_capset virgl2 max uint bad" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sCap (encodeGetCapset 2u 0xFFFFFFFFu 0UL) None))
checkEq "get_capset id 0" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sCap (encodeGetCapset 0u 0u 0UL) None))
checkEq "get_capset unknown id" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sCap (encodeGetCapset 99u 1u 0UL) None))

// Worker profiles, straight from the payload encoder. checkCapsWords expects a
// control header, so an empty one is put in front.
let checkProfileCaps (profile: int) (capsetId: uint32) (version: uint32) (size: int) (words: (int * uint32) list) =
    let name = sprintf "profile %d capset %u v%u" profile capsetId version
    match capsetPayload profile capsetId version with
    | Some payload -> checkCapsWords name size words (Array.append (Array.zeroCreate<byte> 24) payload)
    | None -> check (name + " has a payload") false

// Replaces baseline words: Map.ofList keeps the last entry for an offset.
let scopedV1Words (capsetId: uint32) : (int * uint32) list =
    capsV1Words capsetId @ [ 296, 1u ] // max_uniform_blocks: implicit slot 0, no user UBO

let scopedV2Words : (int * uint32) list =
    capsV2Words
    @ [ 296, 1u // max_uniform_blocks
        764, 8u // max_texture_samplers
        832, 4096u // max_const_buffer_size[0]: vertex, 256 vec4
        836, 4096u ] // max_const_buffer_size[1]: fragment, 256 vec4

// D24S8 adds only sampler mask bit 20 (S8_UINT_Z24_UNORM) to color bits 1..2.
// The exact words keep the depth/stencil mask at 132 and all other formats empty.
let withDepthWord (words: (int * uint32) list) : (int * uint32) list = words @ [ 4, 0x100006u ]

// Profile, D24S8, scoped shaders. 2 and 3 have descriptors without the scoped
// translator, so they get no shader fields.
for (profile, depth, shaders) in
    [ 0, false, false
      1, true, false
      2, false, false
      3, true, false
      6, false, true
      7, true, true ] do
    check (sprintf "profile %d valid" profile) (isValidWorkerProfile profile)
    checkEq (sprintf "profile %d D24S8" profile) depth (supportsDepth24Stencil8 profile)
    checkEq (sprintf "profile %d shader profile" profile) shaders (supportsShaderProfile profile)
    let v1Base = if shaders then scopedV1Words 1u else capsV1Words 1u
    let v2Base = if shaders then scopedV2Words else capsV2Words
    let v1Words = if depth then withDepthWord v1Base else v1Base
    let v2Words = if depth then withDepthWord v2Base else v2Base
    for version in [ 0u; 1u ] do
        checkProfileCaps profile 1u version 308 v1Words
    for version in [ 0u; 1u; 2u ] do
        checkProfileCaps profile 2u version 1408 v2Words

// A valid profile does not widen the accepted ids and versions.
for profile in [ 0; 1; 2; 3; 6; 7 ] do
    for (capsetId, version) in [ 0u, 0u; 1u, 2u; 2u, 3u; 2u, 0xFFFFFFFFu; 99u, 1u ] do
        checkEq (sprintf "profile %d capset %u v%u refused" profile capsetId version) None (capsetPayload profile capsetId version)

// 4 and 5 claim the scoped translator without descriptors. The odd values set
// the D24S8 bit, which grants nothing on an invalid profile.
for profile in [ 4; 5; 8; 9; 14; 15; 16; 256; -1; -2; System.Int32.MinValue; System.Int32.MaxValue ] do
    check (sprintf "profile %d invalid" profile) (not (isValidWorkerProfile profile))
    check (sprintf "profile %d no D24S8" profile) (not (supportsDepth24Stencil8 profile))
    check (sprintf "profile %d no shader profile" profile) (not (supportsShaderProfile profile))
    for (capsetId, version) in [ 1u, 0u; 1u, 1u; 2u, 0u; 2u, 1u; 2u, 2u ] do
        checkEq (sprintf "profile %d capset %u v%u refused" profile capsetId version) None (capsetPayload profile capsetId version)

// ============================================================================
// 3. CTX_CREATE / CTX_DESTROY / Quotas
// ============================================================================

let sCtx = createState ()
checkEq "ctx_create 0 fails" VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID (respCode (processControl sCtx (encodeCtxCreate 0u 0u "bad" 0UL) None))
checkEq "ctx_create 1 ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sCtx (encodeCtxCreate 1u 0u "gl-main" 7UL) None))
checkEq "ctx_create dup fails" VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID (respCode (processControl sCtx (encodeCtxCreate 1u 0u "dup" 0UL) None))

// nlen > 64 rejected on wire
let badNameReq = encodeCtxCreate 99u 0u "x" 0UL
writeU32Le badNameReq 24 65u
checkEq "ctx_create nlen>64 fails" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sCtx badNameReq None))

// Exhaust context quota (default 16)
for i = 2 to defaultMaxContexts do
    let rc = respCode (processControl sCtx (encodeCtxCreate (uint32 i) 0u "ctx" 0UL) None)
    checkEq (sprintf "ctx_create %d ok" i) VIRTIO_GPU_RESP_OK_NODATA rc
checkEq "ctx_create count=16" defaultMaxContexts (activeContextCount sCtx)
checkEq "ctx_create quota OOM" VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY (respCode (processControl sCtx (encodeCtxCreate 999u 0u "oom" 0UL) None))

// Destroy frees slot
checkEq "ctx_destroy unknown fails" VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID (respCode (processControl sCtx (encodeCtxDestroy 888u 0UL) None))
checkEq "ctx_destroy 5 ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sCtx (encodeCtxDestroy 5u 0UL) None))
checkEq "ctx_create after destroy" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sCtx (encodeCtxCreate 999u 0u "reused" 0UL) None))

// ============================================================================
// 4. RESOURCE_CREATE_3D / Validation / Quotas / UNREF
// ============================================================================

let sRes = createState ()
checkEq "res_create id=0 fails" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID (create2D sRes 0u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 4 4)
checkEq "res_create bad fmt" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (create2D sRes 1u 999 4 4)
checkEq "res_create w=0" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (create2D sRes 1u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 0 4)
checkEq "res_create h=0" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (create2D sRes 1u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 4 0)
checkEq "res_create w>max" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (create2D sRes 1u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM (defaultMaxDim + 1) 4)
checkEq "res_create bad target" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sRes (encodeResourceCreate3D 1u 99u 1u 0u 4u 4u 1u 1u 0u 0u 0u 0UL) None))
checkEq "res_create depth>max" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sRes (encodeResourceCreate3D 1u (uint32 PIPE_TEXTURE_3D) 1u 0u 4u 4u (uint32 defaultMaxDepth + 1u) 1u 0u 0u 0u 0UL) None))
checkEq "res_create array>max" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sRes (encodeResourceCreate3D 1u (uint32 PIPE_TEXTURE_2D_ARRAY) 1u 0u 4u 4u 1u (uint32 defaultMaxArraySize + 1u) 0u 0u 0u 0UL) None))
checkEq "res_create level>=max" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sRes (encodeResourceCreate3D 1u (uint32 PIPE_TEXTURE_2D) 1u 0u 4u 4u 1u 1u (uint32 defaultMaxLevels) 0u 0u 0UL) None))
checkEq "res_create bad cube arraySize" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sRes (encodeResourceCreate3D 1u (uint32 PIPE_TEXTURE_CUBE) 1u 0u 4u 4u 1u 1u 0u 0u 0u 0UL) None))
checkEq "res_create cube non-square" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sRes (encodeResourceCreate3D 1u (uint32 PIPE_TEXTURE_CUBE) 1u 0u 4u 8u 1u 6u 0u 0u 0u 0UL) None))

// Valid 2D, 3D, cube, array, mipmapped resources
checkEq "res_create 2D ok" VIRTIO_GPU_RESP_OK_NODATA (create2D sRes 1u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 8 8)
checkEq "res_create dup fails" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID (create2D sRes 1u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 8 8)
checkEq "res_create 3D ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sRes (encodeResourceCreate3D 2u (uint32 PIPE_TEXTURE_3D) 1u 0u 4u 4u 2u 1u 0u 0u 0u 0UL) None))
checkEq "res_create cube ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sRes (encodeResourceCreate3D 3u (uint32 PIPE_TEXTURE_CUBE) 67u 0u 4u 4u 1u 6u 0u 0u 0u 0UL) None))
checkEq "res_create 2D_ARRAY ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sRes (encodeResourceCreate3D 4u (uint32 PIPE_TEXTURE_2D_ARRAY) 1u 0u 4u 4u 1u 3u 1u 0u 0u 0UL) None))

// Tight host byte quota test (no huge allocations)
let tightLimits = { defaultLimits with MaxHostBytes = 1024L }
let sQuota = createStateWithLimits tightLimits
checkEq "tight quota 16x16=1024 ok" VIRTIO_GPU_RESP_OK_NODATA (create2D sQuota 1u 1 16 16)
checkEq "tight quota hostBytes=1024" 1024L (hostBytesUsed sQuota)
checkEq "tight quota extra 1x1 OOM" VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY (create2D sQuota 2u 1 1 1)
checkEq "tight quota overflow-safe 4096x4096 OOM" VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY (create2D sQuota 3u 1 4096 4096)
checkEq "tight quota unref ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sQuota (encodeResourceUnref 1u 0UL) None))
checkEq "tight quota freed" 0L (hostBytesUsed sQuota)
checkEq "tight quota re-alloc ok" VIRTIO_GPU_RESP_OK_NODATA (create2D sQuota 2u 1 16 16)

// Resource count quota (64 max)
let sCount = createState ()
for i = 1 to defaultMaxResources do
    checkEq (sprintf "res_count %d ok" i) VIRTIO_GPU_RESP_OK_NODATA (create2D sCount (uint32 i) 1 2 2)
checkEq "res_count quota OOM" VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY (create2D sCount 100u 1 2 2)
checkEq "res_count unref unknown" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID (respCode (processControl sCount (encodeResourceUnref 999u 0UL) None))

// ============================================================================
// 5. CTX_ATTACH_RESOURCE / DETACH & Cross-Context Isolation
// ============================================================================

let sIso = createState ()
checkEq "iso ctx1" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sIso (encodeCtxCreate 1u 0u "c1" 0UL) None))
checkEq "iso ctx2" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sIso (encodeCtxCreate 2u 0u "c2" 0UL) None))
checkEq "iso res1" VIRTIO_GPU_RESP_OK_NODATA (create2D sIso 10u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 4 4)
checkEq "iso res2" VIRTIO_GPU_RESP_OK_NODATA (create2D sIso 20u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 4 4)

checkEq "iso attach unknown ctx" VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID (respCode (processControl sIso (encodeCtxAttachResource 99u 10u 0UL) None))
checkEq "iso attach unknown res" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID (respCode (processControl sIso (encodeCtxAttachResource 1u 99u 0UL) None))
checkEq "iso attach res1->ctx1" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sIso (encodeCtxAttachResource 1u 10u 0UL) None))
checkEq "iso attach idempotent" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sIso (encodeCtxAttachResource 1u 10u 0UL) None))
checkEq "iso ctx1 attach count=1" 1 (contextAttachmentCount sIso 1u)
checkEq "iso attach res2->ctx2" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sIso (encodeCtxAttachResource 2u 20u 0UL) None))

let isoBuf = Array.zeroCreate<byte> 64
checkEq "iso ctx2 transfer to res1 rejected" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    (respCode (transferWith sIso (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 2u (mkBox 0 0 0 4 4 1) 0UL 10u 0u 0u 0u 0UL) isoBuf))
checkEq "iso ctx2 transfer from res1 rejected" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    (respCode (transferWith sIso (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D 2u (mkBox 0 0 0 4 4 1) 0UL 10u 0u 0u 0u 0UL) isoBuf))
checkEq "iso ctx2 surface on res1 rejected" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    (respCode (processControl sIso (encodeSubmit3D 2u (mkCreateSurface 1u 10u 1 0u 0 0) 0UL) None))
checkEq "iso ctx2 inline write res1 rejected" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    (respCode (processControl sIso (encodeSubmit3D 2u (mkInlineWrite 10u 0u 0u 0u (mkBox 0 0 0 1 1 1) [| 0xAABBCCDDu |]) 0UL) None))
checkEq "iso ctx2 blit res1->res2 rejected" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    (respCode (processControl sIso (encodeSubmit3D 2u (mkBlit 0u 0 0 0 0 20u 0u 1 (mkBox 0 0 0 1 1 1) 10u 0u 1 (mkBox 0 0 0 1 1 1)) 0UL) None))
checkEq "iso ctx2 detach res1 rejected" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    (respCode (processControl sIso (encodeCtxDetachResource 2u 10u 0UL) None))

// Detach blocks subsequent access from original context
checkEq "iso ctx1 detach res1 ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sIso (encodeCtxDetachResource 1u 10u 0UL) None))
checkEq "iso ctx1 transfer after detach rejected" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    (respCode (transferWith sIso (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 4 4 1) 0UL 10u 0u 0u 0u 0UL) isoBuf))

// ============================================================================
// 6. TRANSFER_TO_HOST_3D / TRANSFER_FROM_HOST_3D Round-Trip & Bounds
// ============================================================================

let sXfer = createState ()
checkEq "xfer ctx" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sXfer (encodeCtxCreate 1u 0u "xfer" 0UL) None))
checkEq "xfer res 2D 4x4" VIRTIO_GPU_RESP_OK_NODATA (create2D sXfer 1u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 4 4)
checkEq "xfer attach 2D" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sXfer (encodeCtxAttachResource 1u 1u 0UL) None))

// Padded row stride (24B instead of 16B) and nonzero guest offset (8B)
let xferSrc = Array.zeroCreate<byte> (8 + 24 * 4)
for y = 0 to 3 do
    for x = 0 to 3 do
        let px = 0xFF000000u ||| (uint32 (y * 16 + x))
        writeU32Le xferSrc (8 + y * 24 + x * 4) px
checkEq "xfer 2D to host padded" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 4 4 1) 8UL 1u 0u 24u 0u 0UL) xferSrc))

let xferDst = Array.zeroCreate<byte> (4 * 4 * 4)
checkEq "xfer 2D from host" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D 1u (mkBox 0 0 0 4 4 1) 0UL 1u 0u 0u 0u 0UL) xferDst))
let mutable xferMatch = true
for y = 0 to 3 do
    for x = 0 to 3 do
        let expected = 0xFF000000u ||| (uint32 (y * 16 + x))
        let actual = readU32Le xferDst ((y * 4 + x) * 4)
        if actual <> expected then xferMatch <- false
check "xfer 2D padded roundtrip pixels exact" xferMatch

// Empty box transfer is no-op OK
checkEq "xfer empty box ok" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 0 4 1) 0UL 1u 0u 0u 0u 0UL) xferDst))

// Missing guest backing rejected
checkEq "xfer no backing fails" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 4 4 1) 0UL 1u 0u 0u 0u 0UL) None))

// Out-of-bounds, overflow-wrap, stride, offset checks
checkEq "xfer x+w OOB" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 3 0 0 2 1 1) 0UL 1u 0u 0u 0u 0UL) xferDst))
checkEq "xfer u32 wrap OOB" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u { X = 0xFFFFFFF0u; Y = 0u; Z = 0u; W = 0x20u; H = 1u; D = 1u } 0UL 1u 0u 0u 0u 0UL) xferDst))
checkEq "xfer stride < rowBytes" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 4 2 1) 0UL 1u 0u 8u 0u 0UL) xferDst))
checkEq "xfer layer_stride < slice" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 2 2 1) 0UL 1u 0u 8u 4u 0UL) xferDst))
checkEq "xfer offset overflow" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 2 2 1) 0xFFFFFFFFFFFFFFF8UL 1u 0u 0u 0u 0UL) xferDst))
checkEq "xfer bad level" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 1 1 1) 0UL 1u 1u 0u 0u 0UL) xferDst))

// 3D texture multi-slice transfer with layer_stride and mip level 1
checkEq "xfer res 3D 4x4x2 mip1" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (processControl sXfer (encodeResourceCreate3D 2u (uint32 PIPE_TEXTURE_3D) 1u 0u 4u 4u 2u 1u 1u 0u 0u 0UL) None))
checkEq "xfer attach 3D" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sXfer (encodeCtxAttachResource 1u 2u 0UL) None))
let sliceStride = 80
let src3D = Array.zeroCreate<byte> (sliceStride * 2)
for z = 0 to 1 do
    for y = 0 to 3 do
        for x = 0 to 3 do
            writeU32Le src3D (z * sliceStride + y * 16 + x * 4) (0xA0000000u ||| (uint32 z <<< 16) ||| (uint32 y <<< 8) ||| uint32 x)
checkEq "xfer 3D to host" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 4 4 2) 0UL 2u 0u 16u (uint32 sliceStride) 0UL) src3D))
let dst3D = Array.zeroCreate<byte> (4 * 4 * 2 * 4)
checkEq "xfer 3D from host" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D 1u (mkBox 0 0 0 4 4 2) 0UL 2u 0u 0u 0u 0UL) dst3D))
checkEq "xfer 3D slice0 pixel" 0xA0000203u (readU32Le dst3D ((2 * 4 + 3) * 4))
checkEq "xfer 3D slice1 pixel" 0xA0010102u (readU32Le dst3D (((1 * 4 + 1) * 4 + 2) * 4))
// Mip level 1 of 4x4x2 is 2x2x1
let mip1Src = Array.zeroCreate<byte> (2 * 2 * 1 * 4)
writeU32Le mip1Src 12 0x11223344u
checkEq "xfer 3D mip1 to host" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D 1u (mkBox 0 0 0 2 2 1) 0UL 2u 1u 0u 0u 0UL) mip1Src))
let mip1Dst = Array.zeroCreate<byte> 16
checkEq "xfer 3D mip1 from host" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (transferWith sXfer (encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D 1u (mkBox 0 0 0 2 2 1) 0UL 2u 1u 0u 0u 0UL) mip1Dst))
checkEq "xfer 3D mip1 pixel" 0x11223344u (readU32Le mip1Dst 12)

// ============================================================================
// 7. SUBMIT_3D CLEAR (full + scissored + float32->BGRA8/RGBA8)
// ============================================================================

checkEq "f32 0.0 -> 0" 0uy (float32BitsToUnorm8 (f32Bits 0.0f))
checkEq "f32 0.5 -> 128" 128uy (float32BitsToUnorm8 (f32Bits 0.5f))
checkEq "f32 1.0 -> 255" 255uy (float32BitsToUnorm8 (f32Bits 1.0f))
checkEq "f32 2.5 -> 255" 255uy (float32BitsToUnorm8 (f32Bits 2.5f))
checkEq "f32 -0.25 -> 0" 0uy (float32BitsToUnorm8 (f32Bits -0.25f))
checkEq "f32 NaN -> 0" 0uy (float32BitsToUnorm8 0x7FC00000u)
checkEq "f32 +Inf -> 255" 255uy (float32BitsToUnorm8 0x7F800000u)
checkEq "f32 -Inf -> 0" 0uy (float32BitsToUnorm8 0xFF800000u)

let sClr = createState ()
checkEq "clr ctx" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sClr (encodeCtxCreate 1u 0u "clr" 0UL) None))
checkEq "clr res BGRA8 6x4" VIRTIO_GPU_RESP_OK_NODATA (create2D sClr 1u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 6 4)
checkEq "clr attach" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sClr (encodeCtxAttachResource 1u 1u 0UL) None))

let fullClearCmd =
    concatWords
        [ mkCreateSurface 10u 1u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 0u 0 0
          mkSetFb 0u [| 10u |]
          // RGBA = (1.0, 0.5, 0.0, 1.0) -> BGRA8 LE = 0xFF_FF_80_00
          mkClear PIPE_CLEAR_COLOR0 1.0f 0.5f 0.0f 1.0f ]
checkEq "clr full submit" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sClr (encodeSubmit3D 1u fullClearCmd 0UL) None))
let pxFull = readback2D sClr 1u 1u 6 4
let expectedBg = packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 255uy 128uy 0uy 255uy
check "clr full all pixels match" (pxFull |> Array.forall (fun p -> p = expectedBg))

// Now scissor [2, 5) x [1, 3) and clear to (0.0, 0.0, 1.0, 0.5)
let scissorClearCmd =
    concatWords
        [ mkScissor 0u 2 1 5 3
          mkClear PIPE_CLEAR_COLOR0 0.0f 0.0f 1.0f 0.5f ]
checkEq "clr scissor submit" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sClr (encodeSubmit3D 1u scissorClearCmd 0UL) None))
let pxSc = readback2D sClr 1u 1u 6 4
let expectedSc = packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 0uy 0uy 255uy 128uy
let mutable scOk = true
for y = 0 to 3 do
    for x = 0 to 5 do
        let want = if x >= 2 && x < 5 && y >= 1 && y < 3 then expectedSc else expectedBg
        if pxSc.[y * 6 + x] <> want then scOk <- false
check "clr scissor inside/outside exact" scOk

// Inverted scissor rejected
checkEq "clr inverted scissor fails" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sClr (encodeSubmit3D 1u (mkScissor 0u 4 0 2 3) 0UL) None))

// Clear into RGBA8 surface uses exact R,G,B,A byte order
checkEq "clr res RGBA8 2x2" VIRTIO_GPU_RESP_OK_NODATA (create2D sClr 2u VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM 2 2)
checkEq "clr attach RGBA8" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sClr (encodeCtxAttachResource 1u 2u 0UL) None))
let rgbaCmd =
    concatWords
        [ mkCreateSurface 11u 2u VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM 0u 0 0
          mkSetFb 0u [| 11u |]
          mkScissor 0u 0 0 2 2
          mkClear PIPE_CLEAR_COLOR0 1.0f 0.0f 0.5f 1.0f ]
checkEq "clr RGBA8 submit" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sClr (encodeSubmit3D 1u rgbaCmd 0UL) None))
let pxRgba = readback2D sClr 1u 2u 2 2
checkEq "clr RGBA8 exact LE" 0xFF8000FFu pxRgba.[0]

// ============================================================================
// 8. RESOURCE_INLINE_WRITE + BLIT (1:1, Format Convert, Scissor, Self, Scale)
// ============================================================================

let sBlit = createState ()
checkEq "blit ctx" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sBlit (encodeCtxCreate 1u 0u "blit" 0UL) None))
checkEq "blit src RGBA8 4x4" VIRTIO_GPU_RESP_OK_NODATA (create2D sBlit 1u VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM 4 4)
checkEq "blit dst BGRA8 4x4" VIRTIO_GPU_RESP_OK_NODATA (create2D sBlit 2u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 4 4)
checkEq "blit attach src" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sBlit (encodeCtxAttachResource 1u 1u 0UL) None))
checkEq "blit attach dst" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sBlit (encodeCtxAttachResource 1u 2u 0UL) None))

let inlineSrc =
    [| packPixel VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM 10uy 20uy 30uy 255uy
       packPixel VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM 40uy 50uy 60uy 255uy
       packPixel VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM 70uy 80uy 90uy 255uy
       packPixel VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM 100uy 110uy 120uy 255uy |]
let inlineAndBlit =
    concatWords
        [ mkInlineWrite 1u 0u 0u 0u (mkBox 0 0 0 2 2 1) inlineSrc
          // Blit RGBA8 (0,0,2,2) -> BGRA8 (1,1,2,2) with format conversion
          mkBlit 0u 0 0 0 0 2u 0u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM (mkBox 1 1 0 2 2 1)
                            1u 0u VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM (mkBox 0 0 0 2 2 1) ]
checkEq "inline + blit submit" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sBlit (encodeSubmit3D 1u inlineAndBlit 0UL) None))

let srcOut = readback2D sBlit 1u 1u 4 4
checkEq "inline write src[0,0]" inlineSrc.[0] srcOut.[0]
checkEq "inline write src[1,1]" inlineSrc.[3] srcOut.[1 * 4 + 1]

let dstOut = readback2D sBlit 1u 2u 4 4
checkEq "blit border untouched" 0u dstOut.[0]
checkEq "blit conv dst[1,1]" (packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 10uy 20uy 30uy 255uy) dstOut.[1 * 4 + 1]
checkEq "blit conv dst[2,1]" (packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 40uy 50uy 60uy 255uy) dstOut.[1 * 4 + 2]
checkEq "blit conv dst[1,2]" (packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 70uy 80uy 90uy 255uy) dstOut.[2 * 4 + 1]
checkEq "blit conv dst[2,2]" (packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 100uy 110uy 120uy 255uy) dstOut.[2 * 4 + 2]

// Scissored blit into dst (only (0,0) written)
let scBlit = mkBlit VIRGL_BLIT_S0_SCISSOR_ENABLE 0 0 1 1
                    2u 0u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM (mkBox 0 0 0 2 2 1)
                    1u 0u VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM (mkBox 0 0 0 2 2 1)
checkEq "scissored blit ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sBlit (encodeSubmit3D 1u scBlit 0UL) None))
let dstSc = readback2D sBlit 1u 2u 4 4
checkEq "scissored blit [0,0] written" (packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 10uy 20uy 30uy 255uy) dstSc.[0]
checkEq "scissored blit [1,0] untouched" 0u dstSc.[1]

// Overlapping self-blit on dst: copy (1,1,2,2) -> (2,2,2,2)
let selfBlit = mkBlit 0u 0 0 0 0
                      2u 0u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM (mkBox 2 2 0 2 2 1)
                      2u 0u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM (mkBox 1 1 0 2 2 1)
checkEq "self blit overlap ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sBlit (encodeSubmit3D 1u selfBlit 0UL) None))
let dstSelf = readback2D sBlit 1u 2u 4 4
checkEq "self blit [2,2]" (packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 10uy 20uy 30uy 255uy) dstSelf.[2 * 4 + 2]
checkEq "self blit [3,3]" (packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 100uy 110uy 120uy 255uy) dstSelf.[3 * 4 + 3]

// 2x nearest-neighbor scaled blit from src (0,0,2,2) -> dst (0,0,4,4)
let scaleBlit = mkBlit 0u 0 0 0 0
                       2u 0u VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM (mkBox 0 0 0 4 4 1)
                       1u 0u VIRTIO_GPU_FORMAT_R8G8B8A8_UNORM (mkBox 0 0 0 2 2 1)
checkEq "scale blit 2x ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sBlit (encodeSubmit3D 1u scaleBlit 0UL) None))
let dstScale = readback2D sBlit 1u 2u 4 4
let p00 = packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 10uy 20uy 30uy 255uy
let p11 = packPixel VIRTIO_GPU_FORMAT_B8G8R8A8_UNORM 100uy 110uy 120uy 255uy
check "scale blit top-left 2x2" (dstScale.[0] = p00 && dstScale.[1] = p00 && dstScale.[4] = p00 && dstScale.[5] = p00)
check "scale blit bottom-right 2x2" (dstScale.[10] = p11 && dstScale.[11] = p11 && dstScale.[14] = p11 && dstScale.[15] = p11)

// Out-of-bounds blit & short inline write rejected
let badBlit = mkBlit 0u 0 0 0 0 2u 0u 1 (mkBox 3 3 0 2 2 1) 1u 0u 67 (mkBox 0 0 0 2 2 1)
checkEq "blit OOB rejected" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sBlit (encodeSubmit3D 1u badBlit 0UL) None))
let shortInline = mkInlineWrite 1u 0u 0u 0u (mkBox 0 0 0 2 2 1) [| 1u; 2u |]
checkEq "inline short payload rejected" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sBlit (encodeSubmit3D 1u shortInline 0UL) None))

// ============================================================================
// 9. CREATE/BIND/DESTROY_OBJECT, VIEWPORT, DRAW_VBO, END_TRANSFERS, NOP
// ============================================================================

let sObj = createState ()
checkEq "obj ctx" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sObj (encodeCtxCreate 1u 0u "obj" 0UL) None))
checkEq "obj res" VIRTIO_GPU_RESP_OK_NODATA (create2D sObj 1u 1 4 4)
checkEq "obj attach" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sObj (encodeCtxAttachResource 1u 1u 0UL) None))

let objBatch =
    concatWords
        [ [| virglCmd0 0 0 VIRGL_CCMD_NOP |]
          [| virglCmd0 2 0 VIRGL_CCMD_NOP; 0xDEADBEEFu; 0xCAFEBABEu |]
          [| virglCmd0 1 VIRGL_OBJECT_BLEND VIRGL_CCMD_CREATE_OBJECT; 100u |]
          [| virglCmd0 1 VIRGL_OBJECT_RASTERIZER VIRGL_CCMD_CREATE_OBJECT; 101u |]
          [| virglCmd0 2 VIRGL_OBJECT_SAMPLER_VIEW VIRGL_CCMD_CREATE_OBJECT; 102u; 1u |]
          [| virglCmd0 1 VIRGL_OBJECT_BLEND VIRGL_CCMD_BIND_OBJECT; 100u |]
          [| virglCmd0 1 VIRGL_OBJECT_RASTERIZER VIRGL_CCMD_BIND_OBJECT; 101u |]
          [| virglCmd0 7 0 VIRGL_CCMD_SET_VIEWPORT_STATE; 0u
             f32Bits 2.0f; f32Bits 3.0f; f32Bits 0.5f
             f32Bits 1.0f; f32Bits 2.0f; f32Bits 0.5f |]
          [| virglCmd0 0 0 VIRGL_CCMD_END_TRANSFERS |] ]
checkEq "obj batch ok" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sObj (encodeSubmit3D 1u objBatch 0UL) None))
checkEq "obj count=3" 3 (contextObjectCount sObj 1u)
checkEq "bound blend=100" 100u (contextBoundObject sObj 1u VIRGL_OBJECT_BLEND)
checkEq "bound rast=101" 101u (contextBoundObject sObj 1u VIRGL_OBJECT_RASTERIZER)
checkEq "end transfers=1" 1 (contextEndTransfersCount sObj 1u)
// Well-formed draws are refused before the commands ahead of them run
for draw in [ [| virglCmd0 12 0 VIRGL_CCMD_DRAW_VBO; 0u; 3u; 4u; 0u; 1u; 0u; 0u; 0u; 0u; 0u; 2u; 0u |]
              [| virglCmd0 14 0 VIRGL_CCMD_DRAW_VBO; 0u; 6u; 4u; 1u; 1u; 0u; 0u; 0u; 0u; 0u; 5u; 0u; 0u; 0u |] ] do
    let batch = concatWords [ [| virglCmd0 0 0 VIRGL_CCMD_END_TRANSFERS |]; draw ]
    checkEq (sprintf "draw len=%d rejected" (draw.Length - 1)) VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
        (respCode (processControl sObj (encodeSubmit3D 1u batch 0UL) None))
    checkEq "rejected draw has no side effect" 1 (contextEndTransfersCount sObj 1u)
match contextViewport sObj 1u 0 with
| None -> check "viewport stored" false
| Some vp ->
    checkEq "vp scaleX" (f32Bits 2.0f) vp.ScaleXBits
    checkEq "vp translateY" (f32Bits 2.0f) vp.TranslateYBits

// Wrong type bind fails; destroy clears binding; unbind 0 succeeds
checkEq "bind wrong objType" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sObj (encodeSubmit3D 1u [| virglCmd0 1 VIRGL_OBJECT_RASTERIZER VIRGL_CCMD_BIND_OBJECT; 100u |] 0UL) None))
checkEq "bind dup handle create fails" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sObj (encodeSubmit3D 1u [| virglCmd0 1 VIRGL_OBJECT_BLEND VIRGL_CCMD_CREATE_OBJECT; 100u |] 0UL) None))
checkEq "destroy blend ok" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (processControl sObj (encodeSubmit3D 1u [| virglCmd0 1 0 VIRGL_CCMD_DESTROY_OBJECT; 100u |] 0UL) None))
checkEq "destroy clears bound blend" 0u (contextBoundObject sObj 1u VIRGL_OBJECT_BLEND)
checkEq "obj count=2 after destroy" 2 (contextObjectCount sObj 1u)
checkEq "unbind rast 0 ok" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (processControl sObj (encodeSubmit3D 1u [| virglCmd0 1 VIRGL_OBJECT_RASTERIZER VIRGL_CCMD_BIND_OBJECT; 0u |] 0UL) None))
checkEq "bound rast cleared" 0u (contextBoundObject sObj 1u VIRGL_OBJECT_RASTERIZER)
checkEq "bad draw prim mode" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sObj (encodeSubmit3D 1u [| virglCmd0 12 0 VIRGL_CCMD_DRAW_VBO; 0u; 3u; 99u; 0u; 1u; 0u; 0u; 0u; 0u; 0u; 2u; 0u |] 0UL) None))

// ============================================================================
// 10. Truncated / Bad-Length / Unknown-Opcode Rejection & Atomicity
// ============================================================================

let sBad = createState ()
checkEq "bad ctx" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sBad (encodeCtxCreate 1u 0u "bad" 0UL) None))

// Length exceeds buffer
checkEq "cmd0 len>remaining" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 5 0 VIRGL_CCMD_NOP; 1u |] 0UL) None))
// Unknown opcode
checkEq "unknown opcode 99" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 0 0 99 |] 0UL) None))
// Wrong lengths for commands
checkEq "clear bad len" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 4 0 VIRGL_CCMD_CLEAR; 0u; 0u; 0u; 0u |] 0UL) None))
checkEq "blit bad len" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 2 0 VIRGL_CCMD_BLIT; 0u; 0u |] 0UL) None))
checkEq "end_transfers bad len" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 1 0 VIRGL_CCMD_END_TRANSFERS; 0u |] 0UL) None))
checkEq "fb bad nr_cbufs len" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 2 0 VIRGL_CCMD_SET_FRAMEBUFFER_STATE; 1u; 0u |] 0UL) None))
checkEq "scissor bad len" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 2 0 VIRGL_CCMD_SET_SCISSOR_STATE; 0u; 0u |] 0UL) None))
checkEq "viewport bad len" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 4 0 VIRGL_CCMD_SET_VIEWPORT_STATE; 0u; 0u; 0u; 0u |] 0UL) None))
checkEq "create objType=0" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 1 0 VIRGL_CCMD_CREATE_OBJECT; 1u |] 0UL) None))
checkEq "create objType=99" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (respCode (processControl sBad (encodeSubmit3D 1u [| virglCmd0 1 99 VIRGL_CCMD_CREATE_OBJECT; 1u |] 0UL) None))
checkEq "submit bad ctx" VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID
    (respCode (processControl sBad (encodeSubmit3D 77u [| virglCmd0 0 0 VIRGL_CCMD_NOP |] 0UL) None))

// Unaligned SUBMIT_3D size
let unalignedReq = encodeSubmit3D 1u [| virglCmd0 0 0 VIRGL_CCMD_NOP |] 0UL
writeU32Le unalignedReq 24 3u
checkEq "submit unaligned size" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sBad unalignedReq None))

// Atomicity: END_TRANSFERS followed by unknown opcode must NOT mutate EndTransfersCount
let atomicFail = [| virglCmd0 0 0 VIRGL_CCMD_END_TRANSFERS; virglCmd0 0 0 99 |]
checkEq "atomic fail rc" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (respCode (processControl sBad (encodeSubmit3D 1u atomicFail 0UL) None))
checkEq "atomic no partial commit" 0 (contextEndTransfersCount sBad 1u)

// ============================================================================
// 11. Full Teardown Freeing All Quotas & Multi-Context UNREF Cleanup
// ============================================================================

let sTear = createState ()
for ci = 1 to defaultMaxContexts do
    let _ = processControl sTear (encodeCtxCreate (uint32 ci) 0u "tear" 0UL) None
    ()
for ri = 1 to defaultMaxResources do
    let _ = create2D sTear (uint32 ri) 1 4 4
    ()
// Attach res 1 to both ctx 1 and ctx 2 and create surfaces
checkEq "tear attach c1 r1" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sTear (encodeCtxAttachResource 1u 1u 0UL) None))
checkEq "tear attach c2 r1" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sTear (encodeCtxAttachResource 2u 1u 0UL) None))
checkEq "tear surf c1" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sTear (encodeSubmit3D 1u (mkCreateSurface 5u 1u 1 0u 0 0) 0UL) None))
checkEq "tear surf c2" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sTear (encodeSubmit3D 2u (mkCreateSurface 6u 1u 1 0u 0 0) 0UL) None))

// Unref res 1 detaches it and removes surface objects from BOTH contexts
checkEq "tear unref r1" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sTear (encodeResourceUnref 1u 0UL) None))
check "tear c1 detached r1" (not (isResourceAttachedToContext sTear 1u 1u))
check "tear c2 detached r1" (not (isResourceAttachedToContext sTear 2u 1u))
checkEq "tear c1 objects cleared" 0 (contextObjectCount sTear 1u)
checkEq "tear c2 objects cleared" 0 (contextObjectCount sTear 2u)

// Unref remaining resources and destroy all contexts
for ri = 2 to defaultMaxResources do
    checkEq (sprintf "tear unref r%d" ri) VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sTear (encodeResourceUnref (uint32 ri) 0UL) None))
for ci = 1 to defaultMaxContexts do
    checkEq (sprintf "tear destroy c%d" ci) VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sTear (encodeCtxDestroy (uint32 ci) 0UL) None))

checkEq "tear activeContexts=0" 0 (activeContextCount sTear)
checkEq "tear activeResources=0" 0 (activeResourceCount sTear)
checkEq "tear hostBytes=0" 0L (hostBytesUsed sTear)

// Verify full quotas are reusable
checkEq "reuse ctx1" VIRTIO_GPU_RESP_OK_NODATA (respCode (processControl sTear (encodeCtxCreate 1u 0u "again" 0UL) None))
checkEq "reuse res1" VIRTIO_GPU_RESP_OK_NODATA (create2D sTear 1u 1 8 8)

let sBuf = createState ()
let control req = respCode (processControl sBuf req None)
checkEq "unnegotiated Venus context rejected" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER (control (encodeCtxCreate 1u 4u "vk" 0UL))
checkEq "failed creation did not reserve ctx" VIRTIO_GPU_RESP_OK_NODATA (control (encodeCtxCreate 1u 0u "buf" 0UL))
for id in [1u; 2u] do
    checkEq "R8 byte buffer" VIRTIO_GPU_RESP_OK_NODATA
        (control (encodeResourceCreate3D id 0u 64u 16u 8192u 1u 1u 1u 0u 0u 0u 0UL))
    checkEq "attach byte buffer" VIRTIO_GPU_RESP_OK_NODATA (control (encodeCtxAttachResource 1u id 0UL))
checkEq "buffer quota measured in bytes" 16384L (hostBytesUsed sBuf)
let putBytes = mkInlineWrite 1u 0u 0u 0u (mkBox 8187 0 0 5 1 1) [|0x44332211u; 0x88776655u|]
let copyRegion id offset =
    [| virglCmd0 13 0 VIRGL_CCMD_RESOURCE_COPY_REGION
       id; 0u; offset; 0u; 0u; 1u; 0u; 8187u; 0u; 0u; 5u; 1u; 1u |]
checkEq "copy last five buffer bytes" VIRTIO_GPU_RESP_OK_NODATA
    (control (encodeSubmit3D 1u (Array.append putBytes (copyRegion 2u 1u)) 3UL))
checkEq "overlapping copy rejected" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (control (encodeSubmit3D 1u (copyRegion 1u 8186u) 0UL))
checkEq "wrapping destination rejected" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (control (encodeSubmit3D 1u (copyRegion 2u 0xfffffffeu) 0UL))
let byteRead = Array.create 9 0xffuy
let byteReq = encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D 1u (mkBox 0 0 0 7 1 1) 2UL 2u 0u 0u 0u 0UL
checkEq "byte transfer" VIRTIO_GPU_RESP_OK_NODATA (respCode (transferWith sBuf byteReq byteRead))
checkEq "byte exact, no dword padding" [|255uy;255uy;0uy;17uy;34uy;51uy;68uy;85uy;0uy|] byteRead
checkEq "byte buffer cannot be a color surface" VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
    (control (encodeSubmit3D 1u (mkCreateSurface 3u 1u 1 0u 0 0) 0UL))
checkEq "detach source" VIRTIO_GPU_RESP_OK_NODATA (control (encodeCtxDetachResource 1u 1u 0UL))
checkEq "detached copy rejected" VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID
    (control (encodeSubmit3D 1u (copyRegion 2u 0u) 0UL))
let shortRows = Array.create 88 0xffuy
let rowReq = encodeTransfer3D VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D 1u (mkBox 0 0 0 4 4 1) 0UL 1u 0u 24u 0u 0UL
checkEq "final row does not require trailing padding" VIRTIO_GPU_RESP_OK_NODATA
    (respCode (transferWith sXfer rowReq shortRows))
checkEq "row padding retained" 0xffffffffu (readU32Le shortRows 16)
checkEq "last texel exact" 0xff000033u (readU32Le shortRows 84)

printfn "PASS: %d  FAIL: %d" passed failed
if failed > 0 then exit 1
