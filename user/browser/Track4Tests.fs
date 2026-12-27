module Track4Tests

open System
open System.Collections.Generic
open System.Text
open Gpu.Virgl

let mutable passed = 0
let mutable failed = 0

let private check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let private checkEq (name: string) actual expected =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

let private floatsToBytes (fs: float32[]) : byte[] =
    let bs = Array.zeroCreate<byte> (fs.Length * 4)
    Buffer.BlockCopy(fs, 0, bs, 0, bs.Length)
    bs

let private f64Args (xs: float[]) : byte[] =
    let bs = Array.zeroCreate<byte> (xs.Length * 8)
    Buffer.BlockCopy(xs, 0, bs, 0, bs.Length)
    bs

let private wrI32 (b: byte[]) (off: int) (v: int) =
    b.[off] <- byte (v &&& 0xFF)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private rdI32 (b: byte[]) (off: int) : int =
    (int b.[off] &&& 0xFF)
    ||| ((int b.[off + 1] &&& 0xFF) <<< 8)
    ||| ((int b.[off + 2] &&& 0xFF) <<< 16)
    ||| ((int b.[off + 3] &&& 0xFF) <<< 24)

let private wrF64 (b: byte[]) (off: int) (v: float) =
    let bits = BitConverter.DoubleToInt64Bits v
    wrI32 b off (int (bits &&& 0xFFFFFFFFL))
    wrI32 b (off + 4) (int ((bits >>> 32) &&& 0xFFFFFFFFL))

let private wrF32 (b: byte[]) (off: int) (v: float32) =
    wrI32 b off (BitConverter.SingleToInt32Bits v)

let private makeGuestHarness () =
    let mem = Dictionary<int64, byte>()
    let readMem va (dst: byte[]) off len =
        for i = 0 to len - 1 do
            dst.[off + i] <- match mem.TryGetValue(va + int64 i) with true, v -> v | _ -> 0uy
        true
    let writeMem va (src: byte[]) off len =
        for i = 0 to len - 1 do
            mem.[va + int64 i] <- src.[off + i]
        true
    let st = VmProbe.createRunStateWithGuestMem [||] (fun () -> 0L) (fun _ -> ()) readMem writeMem
    let writeGuestBytes va (bs: byte[]) =
        writeMem va bs 0 bs.Length |> ignore
    (st, writeGuestBytes, readMem)

// ============================================================================
// 1. WebGL2 JS -> BrowserVmSlots -> Gles3Context -> VirglDevice
// ============================================================================
let private runWebGl2Test (label: string) (useVirgl: bool) =
    let audioGraph = WebAudio.createGraph 48000
    let (backendOpt, glTransportOpt) =
        if useVirgl then
            let (b, glT, _) = HostGpuBackend.createVirglGles3Backend audioGraph
            (Some b, Some glT)
        else
            (None, None)
    let mutable presentedW = 0
    let mutable presentedH = 0
    let mutable presentedPx : byte[] = [||]
    let presentFn w h (px: byte[]) =
        presentedW <- w
        presentedH <- h
        presentedPx <- Array.copy px
        1234
    let (st, writeGuest, readGuest) = makeGuestHarness ()
    BrowserVmSlots.attachWithGpuAndPresent st None None None None (BrowserVmSlots.createTimerHintState ()) None backendOpt (Some presentFn)
    let call = st.CustomSlot.Value
    let argVa = 0x20000L
    let stageVa = 0x30000L
    let readVa = 0x40000L
    let glCall ctxId op (args: float[]) =
        writeGuest argVa (f64Args args)
        (call "browser_webgl_call" (int64 ctxId) (int64 op) argVa).Value
    let glCallScalar ctxId op (arg: int64) =
        (call "browser_webgl_call" (int64 ctxId) (int64 op) arg).Value
    let glStage ctxId (bs: byte[]) =
        writeGuest stageVa bs
        (call "browser_webgl_stage" (int64 ctxId) stageVa (int64 bs.Length)).Value

    let ctxId = int (call "browser_webgl_create" 64L 64L 0L).Value
    check (label + " create ctx > 0") (ctxId > 0)

    // Query GL strings
    let verLen = int (glCall ctxId 3 [| float 0x1F02 |])
    check (label + " GL_VERSION len > 0") (verLen > 0)
    let verBuf = Array.zeroCreate<byte> verLen
    check (label + " GL_VERSION readback") (glCallScalar ctxId 101 readVa = int64 verLen)
    readGuest readVa verBuf 0 verLen |> ignore
    check (label + " GL_VERSION text contains WebGL 2.0") ((Encoding.UTF8.GetString verBuf).Contains("WebGL 2.0"))

    // Compile GLSL ES 3.00 vertex & fragment shaders
    let vsSrc = "#version 300 es\nlayout(location=0) in vec2 aPos;\nlayout(location=1) in vec3 aCol;\nout vec3 vCol;\nvoid main() { vCol = aCol; gl_Position = vec4(aPos, 0.0, 1.0); }\n"
    let fsSrc = "#version 300 es\nprecision highp float;\nin vec3 vCol;\nout vec4 fragColor;\nvoid main() { fragColor = vec4(vCol, 1.0); }\n"
    let vs = glCallScalar ctxId 50 0x8B31L
    glStage ctxId (Encoding.UTF8.GetBytes vsSrc) |> ignore
    glCallScalar ctxId 52 vs |> ignore
    glCallScalar ctxId 53 vs |> ignore
    checkEq (label + " vs compiled") (glCallScalar ctxId 54 vs) 1L

    let fs = glCallScalar ctxId 50 0x8B30L
    glStage ctxId (Encoding.UTF8.GetBytes fsSrc) |> ignore
    glCallScalar ctxId 52 fs |> ignore
    glCallScalar ctxId 53 fs |> ignore
    checkEq (label + " fs compiled") (glCallScalar ctxId 54 fs) 1L

    let prog = glCallScalar ctxId 56 0L
    glCall ctxId 58 [| float prog; float vs |] |> ignore
    glCall ctxId 58 [| float prog; float fs |] |> ignore
    glCallScalar ctxId 60 prog |> ignore
    checkEq (label + " prog linked") (glCallScalar ctxId 61 prog) 1L
    glCallScalar ctxId 63 prog |> ignore

    // Upload fullscreen-ish RGB triangle (top red, bottom-left green, bottom-right blue)
    let verts = [|
         0.0f;  0.8f;   1.0f; 0.0f; 0.0f;
        -0.8f; -0.8f;   0.0f; 1.0f; 0.0f;
         0.8f; -0.8f;   0.0f; 0.0f; 1.0f
    |]
    let vbo = glCallScalar ctxId 30 0L
    glCall ctxId 32 [| float 0x8892; float vbo |] |> ignore
    let vBytes = floatsToBytes verts
    glStage ctxId vBytes |> ignore
    glCall ctxId 33 [| float 0x8892; float vBytes.Length; float 0x88E4; 1.0 |] |> ignore
    glCallScalar ctxId 43 0L |> ignore
    glCall ctxId 45 [| 0.0; 2.0; float 0x1406; 0.0; 20.0; 0.0 |] |> ignore
    glCallScalar ctxId 43 1L |> ignore
    glCall ctxId 45 [| 1.0; 3.0; float 0x1406; 0.0; 20.0; 8.0 |] |> ignore

    // Clear to dark blue, draw triangle
    glCall ctxId 5 [| 0.0; 0.0; 64.0; 64.0 |] |> ignore
    glCall ctxId 7 [| 0.0; 0.0; 0.5; 1.0 |] |> ignore
    glCall ctxId 10 [| float 0x4000 |] |> ignore
    glCall ctxId 120 [| 4.0; 0.0; 3.0 |] |> ignore

    // ReadPixels (bottom-up OpenGL coords)
    let pxLen = int (glCall ctxId 124 [| 0.0; 0.0; 64.0; 64.0; float 0x1908; float 0x1401 |])
    checkEq (label + " readPixels byteLen") pxLen (64 * 64 * 4)
    let px = Array.zeroCreate<byte> pxLen
    checkEq (label + " readPixels copyback") (glCallScalar ctxId 101 readVa) (int64 pxLen)
    readGuest readVa px 0 pxLen |> ignore
    // Corner (2,2) should be clear color (0, 0, ~128, 255)
    let cornerOff = (2 * 64 + 2) * 4
    check (label + " corner blue clear") (px.[cornerOff] < 10uy && px.[cornerOff + 1] < 10uy && px.[cornerOff + 2] >= 120uy && px.[cornerOff + 3] = 255uy)
    // Center (32, 32) should be inside triangle (red+green+blue mix, NOT dark blue clear)
    let centerOff = (32 * 64 + 32) * 4
    check (label + " center triangle lit") (px.[centerOff] > 40uy && px.[centerOff + 1] > 40uy && px.[centerOff + 3] = 255uy)

    // Present (top-down RGBA8) -> callback receives 64x64 top-down pixels
    checkEq (label + " present return offset") (glCallScalar ctxId 125 0L) 1234L
    checkEq (label + " present width") presentedW 64
    checkEq (label + " present height") presentedH 64
    checkEq (label + " present len") presentedPx.Length (64 * 64 * 4)
    // Top-down row 10 center x=32 is near NDC y=+0.7 (red vertex!)
    let topTriOff = (10 * 64 + 32) * 4
    check (label + " present top-down red apex") (presentedPx.[topTriOff] > 180uy && presentedPx.[topTriOff + 2] < 80uy)

    // VirGL3D transport validation assertions
    match glTransportOpt with
    | Some t ->
        check (label + " virgl zero errors") t.LastError.IsNone
        check (label + " virgl validated submits > 0") (t.ValidatedSubmits > 0)
        check (label + " virgl Shader obj") (t.HasObjectType ObjectType.Shader)
        check (label + " virgl Surface obj") (t.HasObjectType ObjectType.Surface)
        check (label + " virgl Blend obj") (t.HasObjectType ObjectType.Blend)
        check (label + " virgl VertexElements obj") (t.HasObjectType ObjectType.VertexElements)
        check (label + " virgl Clear cmd") (t.HasCommand ContextCmd.Clear)
        check (label + " virgl DrawVbo cmd") (t.HasCommand ContextCmd.DrawVbo)
    | None -> ()

    glCallScalar ctxId 999 0L |> ignore

// ============================================================================
// 2. WebGPU JS -> BrowserVmSlots -> VirglDevice + Gpu.Wgsl (and SW fallback)
// ============================================================================
let private runWebGpuTest (label: string) (useVirgl: bool) =
    let audioGraph = WebAudio.createGraph 48000
    let (backendOpt, gpuTransportOpt) =
        if useVirgl then
            let (b, _, gpuT) = HostGpuBackend.createVirglGles3Backend audioGraph
            (Some b, Some gpuT)
        else
            (None, None)
    let mutable presentedW = 0
    let mutable presentedH = 0
    let mutable presentedPx : byte[] = [||]
    let presentFn w h (px: byte[]) =
        presentedW <- w
        presentedH <- h
        presentedPx <- Array.copy px
        5678
    let (st, writeGuest, readGuest) = makeGuestHarness ()
    BrowserVmSlots.attachWithGpuAndPresent st None None None None (BrowserVmSlots.createTimerHintState ()) None backendOpt (Some presentFn)
    let call = st.CustomSlot.Value
    let argVa = 0x50000L
    let stageVa = 0x60000L
    let readVa = 0x70000L
    let gpuCall op (args: float[]) extra =
        writeGuest argVa (f64Args args)
        (call "browser_webgpu_call" (int64 op) argVa (int64 extra)).Value
    let gpuCallScalar op (arg: int64) extra =
        (call "browser_webgpu_call" (int64 op) arg (int64 extra)).Value
    let gpuStage (bs: byte[]) =
        writeGuest stageVa bs
        (call "browser_webgpu_stage" 0L stageVa (int64 bs.Length)).Value

    // Adapter init
    checkEq (label + " requestAdapter") (gpuCallScalar 1 0L 0) 1L

    // Buffer write / readback round-trip
    let bufId = gpuCall 10 [| 64.0; float 0x2C |] 0
    check (label + " createBuffer > 0") (bufId > 0L)
    let payload = [| 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy |]
    gpuStage payload |> ignore
    gpuCall 12 [| float bufId; 8.0 |] 0 |> ignore
    checkEq (label + " readBuffer size") (gpuCall 13 [| float bufId; 8.0; 8.0 |] 0) 8L
    let rb = Array.zeroCreate<byte> 8
    checkEq (label + " readBuffer copyback") (gpuCallScalar 3 readVa 0) 8L
    readGuest readVa rb 0 8 |> ignore
    checkEq (label + " readBuffer bytes match") rb payload

    // Texture + view + WGSL shader + render pipeline
    let texId = gpuCall 20 [| 32.0; 32.0; 0.0; float 0x11 |] 0
    let viewId = gpuCallScalar 21 texId 0
    check (label + " createTexture & view") (texId > 0L && viewId > 0L)

    let wgsl = """
struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) col: vec4<f32>,
};
@vertex
fn vs_main(@location(0) pos: vec4<f32>, @location(1) col: vec4<f32>) -> VsOut {
    var out: VsOut;
    out.pos = pos;
    out.col = col;
    return out;
}
@fragment
fn fs_main(@location(0) col: vec4<f32>) -> @location(0) vec4<f32> {
    return col;
}
"""
    gpuStage (Encoding.UTF8.GetBytes wgsl) |> ignore
    let shId = gpuCallScalar 30 0L 0
    check (label + " createShaderModule > 0") (shId > 0L)

    // Render pipeline: bgl=0(auto), vs=shId, fs=shId, fmt=rgba8, noDepth, triList, cullNone, 1 vb (stride=32, 2 attrs)
    gpuStage (Encoding.UTF8.GetBytes "vs_main\nfs_main") |> ignore
    let rpArgs = [|
        0.0; float shId; float shId; 0.0; 0.0; 2.0; 0.0; 0.0; 0.0; 1.0
        32.0; 0.0; 2.0
        4.0; 0.0; 0.0
        4.0; 16.0; 1.0
    |]
    let pipeId = gpuCall 52 rpArgs rpArgs.Length
    check (label + " createRenderPipeline > 0") (pipeId > 0L)

    // Upload triangle vertex buffer (pos vec4 + color vec4)
    let vbId = gpuCall 10 [| 96.0; float 0x28 |] 0
    let verts = [|
         0.0f;  0.8f; 0.0f; 1.0f;   1.0f; 0.0f; 0.0f; 1.0f;
        -0.8f; -0.8f; 0.0f; 1.0f;   0.0f; 1.0f; 0.0f; 1.0f;
         0.8f; -0.8f; 0.0f; 1.0f;   0.0f; 0.0f; 1.0f; 1.0f
    |]
    gpuStage (floatsToBytes verts) |> ignore
    gpuCall 12 [| float vbId; 0.0 |] 0 |> ignore

    // Readback buffer for copyTextureToBuffer
    let readbackBufId = gpuCall 10 [| float (32 * 32 * 4); float 0x0C |] 0

    // Encode render pass: clear green-ish, set pipeline, draw 3 verts, copyTextureToBuffer
    let encId = gpuCallScalar 60 0L 0
    gpuCall 61 [| float encId; float viewId; 1.0; 0.1; 0.4; 0.2; 1.0; 0.0; 1.0 |] 0 |> ignore
    gpuCall 62 [| float encId; float pipeId |] 0 |> ignore
    gpuCall 64 [| float encId; 0.0; float vbId; 0.0 |] 0 |> ignore
    gpuCall 66 [| float encId; 3.0; 1.0; 0.0; 0.0 |] 0 |> ignore
    gpuCallScalar 68 encId 0 |> ignore
    gpuCall 76 [| float encId; float texId; float readbackBufId; 0.0; float (32 * 4); 32.0; 32.0 |] 0 |> ignore
    let cmdId = gpuCallScalar 77 encId 0
    gpuCall 78 [| float cmdId |] 1 |> ignore

    // Verify readback pixels via copyTextureToBuffer
    let nRead = int (gpuCall 13 [| float readbackBufId; 0.0; float (32 * 32 * 4) |] 0)
    checkEq (label + " copyTextureToBuffer size") nRead (32 * 32 * 4)
    let texPx = Array.zeroCreate<byte> nRead
    gpuCallScalar 3 readVa 0 |> ignore
    readGuest readVa texPx 0 nRead |> ignore
    let bgOff = (1 * 32 + 1) * 4
    check (label + " background clear color") (texPx.[bgOff] >= 20uy && texPx.[bgOff] <= 35uy && texPx.[bgOff + 1] >= 95uy && texPx.[bgOff + 1] <= 110uy && texPx.[bgOff + 2] >= 45uy && texPx.[bgOff + 2] <= 60uy && texPx.[bgOff + 3] = 255uy)
    let triOff = (16 * 32 + 16) * 4
    check (label + " triangle center rendered") (texPx.[triOff] > 50uy && texPx.[triOff + 3] = 255uy)

    // Present texture
    checkEq (label + " presentTextureToShm") (gpuCallScalar 80 texId 0) 5678L
    checkEq (label + " presentW") presentedW 32
    checkEq (label + " presentH") presentedH 32
    checkEq (label + " presentLen") presentedPx.Length (32 * 32 * 4)

    match gpuTransportOpt with
    | Some t ->
        check (label + " virgl zero errors") t.LastError.IsNone
        check (label + " virgl validated submits > 0") (t.ValidatedSubmits > 0)
        check (label + " virgl Shader obj") (t.HasObjectType ObjectType.Shader)
        check (label + " virgl Surface obj") (t.HasObjectType ObjectType.Surface)
        check (label + " virgl Clear cmd") (t.HasCommand ContextCmd.Clear)
        check (label + " virgl DrawVbo cmd") (t.HasCommand ContextCmd.DrawVbo)
    | None -> ()

// ============================================================================
// 3. WebAudio PCM Mixing/Output Node Graph + Ring + JS builtin bridge
// ============================================================================
let private runWebAudioTests () =
    // Ring buffer wraparound, underrun, overrun
    let ring = WebAudio.createPcmRing 8
    checkEq "ring initial avail" (WebAudio.pcmRingAvailable ring) 0
    checkEq "ring initial space" (WebAudio.pcmRingSpace ring) 8
    let p1 = Array.init 6 (fun i -> WebAudio.pcmPackStereo (100 * i) (-100 * i))
    checkEq "ring write 6" (WebAudio.pcmRingWriteFrames ring p1 0 6) 6
    let r1 = Array.zeroCreate<int> 4
    checkEq "ring read 4" (WebAudio.pcmRingReadFrames ring r1 0 4) 4
    checkEq "ring r1[2] L" (WebAudio.pcmSampleLeft r1.[2]) 200
    checkEq "ring r1[2] R" (WebAudio.pcmSampleRight r1.[2]) -200
    // Wraparound write 6 (space is 6)
    let p2 = Array.init 8 (fun i -> WebAudio.pcmPackStereo (1000 + i) (2000 + i))
    checkEq "ring overrun write capped to 6" (WebAudio.pcmRingWriteFrames ring p2 0 8) 6
    checkEq "ring overrun count" ring.Overruns 2L
    // Underrun read 10 (avail is 8)
    let r2 = Array.zeroCreate<int> 10
    checkEq "ring underrun read returns 8" (WebAudio.pcmRingReadFrames ring r2 0 10) 8
    checkEq "ring underrun count" ring.Underruns 2L
    checkEq "ring wrap frame matches" (WebAudio.pcmSampleLeft r2.[2]) 1000
    checkEq "ring underrun tail zeroed" r2.[9] 0
    // Stereo clamping
    checkEq "stereo clamp hi" (WebAudio.pcmSampleRight (WebAudio.pcmPackStereo -50000 50000)) 32767
    checkEq "stereo clamp lo" (WebAudio.pcmSampleLeft (WebAudio.pcmPackStereo -50000 50000)) -32768

    // OscillatorNode (Sine 480 Hz @ 48 kHz -> exact 100-frame period!)
    let g = WebAudio.createGraph 48000
    let outRing = WebAudio.createPcmRing 2048
    WebAudio.attachRing g outRing
    let mutable hookCalls = 0
    let mutable hookFrames = 0
    WebAudio.setPeriodHook g (Some (fun _ n -> hookCalls <- hookCalls + 1; hookFrames <- hookFrames + n))

    let osc = WebAudio.createOscillator g WebAudio.Sine 480.0
    let g1 = WebAudio.createGain g 0.5
    let g2 = WebAudio.createGain g 0.5 // total gain = 0.25
    WebAudio.connectOscillator osc g1.Id
    WebAudio.connectGain g1 g2.Id
    WebAudio.connectGain g2 WebAudio.DestinationNodeId
    WebAudio.startOscillator osc 0L

    let block = Array.zeroCreate<int> 200
    checkEq "renderBlock count" (WebAudio.renderBlock g 200 block) 200
    checkEq "period hook called" hookCalls 1
    checkEq "period hook frames" hookFrames 200
    checkEq "ring hook received frames" (WebAudio.pcmRingAvailable outRing) 200
    // Quarter period (frame 25) should be peak ~ 0.25 * 32767 = 8191
    let peak = WebAudio.pcmSampleLeft block.[25]
    check "sine quarter-period peak ~8191" (abs (peak - 8191) <= 10)
    // Half period (frame 50) should be near 0
    check "sine half-period near zero" (abs (WebAudio.pcmSampleLeft block.[50]) <= 10)
    // Three-quarter period (frame 75) should be negative peak ~ -8191
    check "sine 3/4-period neg peak ~-8191" (abs (WebAudio.pcmSampleLeft block.[75] + 8191) <= 10)

    // Square / Sawtooth / Triangle waveforms + Gain cycle guard
    let gWf = WebAudio.createGraph 48000
    let sq = WebAudio.createOscillator gWf WebAudio.Square 480.0
    sq.Gain <- 0.5
    WebAudio.startOscillator sq 0L
    let sqBuf = Array.zeroCreate<int> 100
    WebAudio.renderBlock gWf 100 sqBuf |> ignore
    check "square first half +16383" (WebAudio.pcmSampleLeft sqBuf.[10] > 16000)
    check "square second half -16383" (WebAudio.pcmSampleLeft sqBuf.[60] < -16000)

    let gSaw = WebAudio.createGraph 48000
    let saw = WebAudio.createOscillator gSaw WebAudio.Sawtooth 480.0
    WebAudio.startOscillator saw 0L
    let sawBuf = Array.zeroCreate<int> 100
    WebAudio.renderBlock gSaw 100 sawBuf |> ignore
    check "sawtooth monotonic ramp" (WebAudio.pcmSampleLeft sawBuf.[10] < WebAudio.pcmSampleLeft sawBuf.[40] && WebAudio.pcmSampleLeft sawBuf.[40] < WebAudio.pcmSampleLeft sawBuf.[90])

    let gTri = WebAudio.createGraph 48000
    let tri = WebAudio.createOscillator gTri WebAudio.Triangle 480.0
    WebAudio.startOscillator tri 0L
    let triBuf = Array.zeroCreate<int> 100
    WebAudio.renderBlock gTri 100 triBuf |> ignore
    check "triangle peak at 25" (WebAudio.pcmSampleLeft triBuf.[25] > 32000)
    check "triangle trough at 75" (WebAudio.pcmSampleLeft triBuf.[75] < -32000)

    // Gain cycle guard: A -> B -> A must terminate cleanly and output silence
    let gCyc = WebAudio.createGraph 48000
    let cycOsc = WebAudio.createOscillator gCyc WebAudio.Square 440.0
    let ga = WebAudio.createGain gCyc 1.0
    let gb = WebAudio.createGain gCyc 1.0
    WebAudio.connectOscillator cycOsc ga.Id
    WebAudio.connectGain ga gb.Id
    WebAudio.connectGain gb ga.Id
    WebAudio.startOscillator cycOsc 0L
    let cycBuf = Array.zeroCreate<int> 64
    WebAudio.renderBlock gCyc 64 cycBuf |> ignore
    checkEq "gain cycle outputs silence" cycBuf.[0] 0

    // AudioBufferSourceNode: stereo, playbackRate=2x, loop, stopFrame
    let gBuf = WebAudio.createGraph 48000
    let samples = [| 0.25; -0.25; 0.50; -0.50; 0.75; -0.75; 1.00; -1.00 |] // 4 stereo frames
    let bSrc = WebAudio.createBufferSource gBuf 2 48000 samples
    bSrc.Loop <- true
    bSrc.LoopStart <- 0.0
    bSrc.LoopEnd <- 4.0 / 48000.0
    bSrc.PlaybackRate <- 2.0
    WebAudio.startBufferSource bSrc 0L 0.0
    let outBuf = Array.zeroCreate<int> 4
    WebAudio.renderBlock gBuf 4 outBuf |> ignore
    check "bufSrc frame0 L~0.25" (abs (WebAudio.pcmSampleLeft outBuf.[0] - 8191) <= 2)
    check "bufSrc frame0 R~-0.25" (abs (WebAudio.pcmSampleRight outBuf.[0] + 8191) <= 2)
    // PlaybackRate=2 skips to frame 2 (0.75, -0.75) then loops back to frame 0
    check "bufSrc frame1 L~0.75 (2x)" (abs (WebAudio.pcmSampleLeft outBuf.[1] - 24575) <= 2)
    check "bufSrc frame2 loops to frame0" (abs (WebAudio.pcmSampleLeft outBuf.[2] - 8191) <= 2)

    // JS builtin browser_webaudio_call -> BrowserVmSlots -> WebAudio.AudioGraph
    let jsAudioGraph = WebAudio.createGraph 48000
    WebAudio.attachRing jsAudioGraph (WebAudio.createPcmRing 4096)
    let (jsBackend, _, _) = HostGpuBackend.createVirglGles3Backend jsAudioGraph
    let (st, writeGuest, _) = makeGuestHarness ()
    BrowserVmSlots.attachWithGpu st None None None None (BrowserVmSlots.createTimerHintState ()) None (Some jsBackend)
    let call = st.CustomSlot.Value
    let va = 0x80000L
    let waCall op (payload: byte[]) =
        writeGuest va payload
        let h = int (call "browser_webaudio_call" (int64 op) va (int64 payload.Length)).Value
        VmProbe.bufferTryGetBytes st.Buffers h |> Option.defaultValue [||]

    let createOscMsg = Array.zeroCreate<byte> 9
    createOscMsg.[0] <- 0uy // Sine
    wrF64 createOscMsg 1 480.0
    let oscId = rdI32 (waCall 1 createOscMsg) 0
    check "js webaudio oscId > 0" (oscId > 0)

    let createGainMsg = Array.zeroCreate<byte> 8
    wrF64 createGainMsg 0 0.5
    let gainId = rdI32 (waCall 2 createGainMsg) 0
    check "js webaudio gainId > 0" (gainId > 0)

    let connMsg = Array.zeroCreate<byte> 9
    connMsg.[0] <- 0uy; wrI32 connMsg 1 oscId; wrI32 connMsg 5 gainId
    checkEq "js webaudio connect osc->gain" (rdI32 (waCall 4 connMsg) 0) 1

    let startMsg = Array.zeroCreate<byte> 8
    wrI32 startMsg 0 oscId; wrI32 startMsg 4 0
    checkEq "js webaudio start osc" (rdI32 (waCall 5 startMsg) 0) 1

    let renderMsg = Array.zeroCreate<byte> 4
    wrI32 renderMsg 0 100
    let pcmReply = waCall 11 renderMsg
    checkEq "js webaudio rendered 100 frames" (rdI32 pcmReply 0) 100
    checkEq "js webaudio reply bytes" pcmReply.Length (4 + 100 * 4)
    let peakStereo = rdI32 pcmReply (4 + 25 * 4)
    let peakL = WebAudio.pcmSampleLeft peakStereo
    check "js webaudio sine peak ~16383" (abs (peakL - 16383) <= 15)

    // Verify ring buffer received the JS-rendered frames
    let ringMsg = Array.zeroCreate<byte> 4
    wrI32 ringMsg 0 100
    let ringReply = waCall 12 ringMsg
    checkEq "js webaudio ring read 100 frames" (rdI32 ringReply 0) 100

    // BufferSource via JS builtin
    let srcMsg = Array.zeroCreate<byte> (12 + 4 * 4)
    wrI32 srcMsg 0 1; wrI32 srcMsg 4 48000; wrI32 srcMsg 8 4
    wrF32 srcMsg 12 0.1f; wrF32 srcMsg 16 0.2f; wrF32 srcMsg 20 0.3f; wrF32 srcMsg 24 0.4f
    let srcId = rdI32 (waCall 3 srcMsg) 0
    check "js webaudio bufSrc id > 0" (srcId > 0)

[<EntryPoint>]
let main _ =
    runWebGl2Test "webgl2-virgl-gles3" true
    runWebGl2Test "webgl2-sw-fallback" false
    runWebGpuTest "webgpu-virgl" true
    runWebGpuTest "webgpu-sw-fallback" false
    runWebAudioTests ()
    printfn "Track4Tests: %d passed, %d failed" passed failed
    if failed > 0 then 1 else 0
