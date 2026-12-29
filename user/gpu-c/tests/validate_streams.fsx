// Validate VirGL3D streams dumped by BOTH gles_3d_demo and vk_3d_demo
// through services/graphics/gpu_render_seam.fs renderValidateAndRewriteStream.
#load "../../../services/graphics/gpu_render_seam.fs"

open System
open System.IO
open GpuRenderSeam

let validateDump (label: string) (prefix: string) =
    let resPath = prefix + "_0.res.bin"
    let streamPath = prefix + "_0.stream.bin"
    let resBytes = File.ReadAllBytes resPath
    let streamBytes = File.ReadAllBytes streamPath
    if resBytes.Length % 36 <> 0 then failwithf "%s: bad resBytes len %d" label resBytes.Length
    if streamBytes.Length % 4 <> 0 then failwithf "%s: bad streamBytes len %d" label streamBytes.Length
    let nRes = resBytes.Length / 36
    let resources =
        Array.init nRes (fun i ->
            let word k = BitConverter.ToInt32(resBytes, i * 36 + k * 4)
            let resource: RenderUser3dResource =
                { ClientResId = word 0; Target = word 1; Format = word 2; Bind = word 3; Width = word 4
                  Height = word 5; ByteSize = word 6; UploadOffset = word 7; UploadBytes = word 8 }
            resource)
    let deviceIds = Array.init nRes (fun i -> 100 + i)
    let nWords = streamBytes.Length / 4
    let words = Array.init nWords (fun i -> BitConverter.ToInt32(streamBytes, i * 4))
    let outWords = Array.zeroCreate<int> nWords
    let rc = renderValidateAndRewriteStream words resources deviceIds outWords
    if rc <> RENDER_OK then failwithf "FAIL %s: renderValidateAndRewriteStream returned %d" label rc
    // Confirm every resource descriptor also passes renderCreate!
    let t = renderTableCreate 1
    for i = 0 to nRes - 1 do
        let r = resources.[i]
        let req: RenderCreateReq =
            { Target = r.Target
              Format = r.Format
              Bind = r.Bind
              Width = r.Width
              Height = r.Height
              ByteSize = r.ByteSize }
        let struct (crc, _) = renderCreate t 0 req 0
        if crc <> RENDER_OK then failwithf "FAIL %s: res[%d] renderCreate returned %d" label i crc
    // Negative test: confirm corrupted opcode fails closed
    let bad = Array.copy words
    bad.[0] <- 0x000000FF
    if renderValidateAndRewriteStream bad resources deviceIds outWords <> RENDER_ERR_BAD_OPCODE then
        failwithf "FAIL %s: bad opcode was not rejected" label
    // Print embedded TGSI shaders for visual confirmation
    printfn "PASS %s: %d resources, %d dwords (%d bytes) validated & rewritten cleanly!" label nRes nWords streamBytes.Length

validateDump "gles_3d_demo" "/tmp/rbt_gpu_c_gles"
validateDump "vk_3d_demo" "/tmp/rbt_gpu_c_vk"
validateDump "blend_fbo" "/tmp/rbt_gpu_c_blend_fbo"

// Explicitly inspect blend_fbo stream for alpha-blend state & offscreen FBO resource bind flags
let bfRes = File.ReadAllBytes "/tmp/rbt_gpu_c_blend_fbo_0.res.bin"
let bfStream = File.ReadAllBytes "/tmp/rbt_gpu_c_blend_fbo_0.stream.bin"
let bfBind0 = BitConverter.ToInt32(bfRes, 12)
let bfW0 = BitConverter.ToInt32(bfRes, 16)
let bfH0 = BitConverter.ToInt32(bfRes, 20)
if bfW0 <> 64 || bfH0 <> 64 then failwithf "FAIL blend_fbo: expected 64x64 offscreen FBO, got %dx%d" bfW0 bfH0
if (bfBind0 &&& RENDER_BIND_RENDER_TARGET) = 0 || (bfBind0 &&& RENDER_BIND_SAMPLER_VIEW) = 0 || (bfBind0 &&& RENDER_BIND_SCANOUT) <> 0 then
    failwithf "FAIL blend_fbo: unexpected offscreen FBO bind flags 0x%X" bfBind0
let bfWords = Array.init (bfStream.Length / 4) (fun i -> BitConverter.ToInt32(bfStream, i * 4))
let mutable pos = 0
let mutable sawSrcAlphaBlend = false
let mutable sawSurface = false
let mutable sawSetFb = false
while pos < bfWords.Length do
    let cmd0 = bfWords.[pos]
    let ccmd = cmd0 &&& 0xFF
    let objType = (cmd0 >>> 8) &&& 0xFF
    let len = (cmd0 >>> 16) &&& 0xFFFF
    if ccmd = VIRGL_CCMD_CREATE_OBJECT && objType = VIRGL_OBJ_BLEND && len = 11 then
        let s2 = uint32 bfWords.[pos + 4]
        let blendEn = (s2 &&& 1u) <> 0u
        let rgbSf = (s2 >>> 4) &&& 0x1Fu
        let rgbDf = (s2 >>> 9) &&& 0x1Fu
        let aSf = (s2 >>> 17) &&& 0x1Fu
        let aDf = (s2 >>> 22) &&& 0x1Fu
        let cmask = (s2 >>> 27) &&& 0xFu
        if blendEn && rgbSf = 0x04u && rgbDf = 0x14u && aSf = 0x04u && aDf = 0x14u && cmask = 0xFu then
            sawSrcAlphaBlend <- true
    elif ccmd = VIRGL_CCMD_CREATE_OBJECT && objType = VIRGL_OBJ_SURFACE then
        sawSurface <- true
    elif ccmd = VIRGL_CCMD_SET_FRAMEBUFFER_STATE then
        sawSetFb <- true
    pos <- pos + 1 + len
if not sawSrcAlphaBlend then failwith "FAIL blend_fbo: missing GL_SRC_ALPHA / GL_ONE_MINUS_SRC_ALPHA VirGL BLEND packet"
if not sawSurface then failwith "FAIL blend_fbo: missing SURFACE packet for offscreen FBO"
if not sawSetFb then failwith "FAIL blend_fbo: missing SET_FRAMEBUFFER_STATE packet for offscreen FBO"
printfn "PASS blend_fbo: offscreen 64x64 FBO + SRC_ALPHA/INV_SRC_ALPHA BLEND state verified!"
printfn "ALL HOST STREAM VALIDATIONS PASSED"
