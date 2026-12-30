// Test-only native export: geometry lifetime, indexed draw, texture rebind, depth and sampler on a physical GPU.
module GraphicsResourceProbe

open EnvGraphics
open EnvironmentRuntime

module P = Rbt.Gpu.Render.Portable

/// The RGIR bytes between the length word at `start` and the trailing label word before `at`.
let private kernel (data: byte[]) (start: int) (at: int) : byte[] =
    let count: int = at - start - 8
    let bytes: byte[] = Array.zeroCreate (if count > 0 then count else 0)
    for index in 0 .. count - 1 do
        bytes.[index] <- data.[start + 4 + index]
    bytes

/// Passes input 0 through as the position and the R/G components of input 1 as the UV.
let private vertexKernel () : byte[] =
    let w = P.newWriter (Array.zeroCreate 512)
    let start: int = P.beginShader w 1L P.StageVertex
    P.u32 w 2
    P.slot w 0 4
    P.slot w 1 4
    P.u32 w 1
    P.slot w 0 2
    P.beginBody w 0 5 8
    P.loadInput w 0 4 0
    P.loadInput w 1 4 1
    P.extract w 2 1 0
    P.extract w 3 1 1
    P.compose2 w 4 2 3
    P.storePosition w 0
    P.storeOutput w 0 4
    P.endShader w start
    kernel w.Data start w.At

/// Samples the texture at the interpolated UV. The writer emits binding 0; the renderer binds textures at 2.
let private fragmentKernel () : byte[] =
    let w = P.newWriter (Array.zeroCreate 512)
    let start: int = P.beginShader w 2L P.StageFragment
    P.u32 w 1
    P.slot w 0 2
    P.u32 w 1
    P.slot w 0 4
    let bodyStart: int = w.At
    P.beginBody w 1 2 4
    w.Data.[bodyStart + 12] <- 2uy
    P.loadInput w 0 2 0
    P.sampleTexture w 1 0
    w.Data.[w.At - 8] <- 2uy
    P.storeOutput w 0 1
    P.endShader w start
    kernel w.Data start w.At

/// Corner `index` of a full-target strip, as float32 bits: z = 0.5, w = 1, UV = (0.5, 0.5).
let private corner (index: int) : FloatVertex =
    let half: int = 1056964608
    let minusOne: int = -1082130432
    { X = (if index = 1 || index = 3 then P.One else minusOne)
      Y = (if index >= 2 then P.One else minusOne)
      Z = half
      W = P.One
      R = half
      G = half
      B = 0
      A = P.One }

let private draw (target: Target) (program: Program) (image: Texture) (geometry: Geometry) (index: Indices option) (first: int) : bool =
    let raster: Raster =
        { Cull = 0
          Front = 0
          Topology = 4
          Depth = 1
          DepthWrite = true
          SrcBlend = -1
          DstBlend = -1 }
    let empty: int[] = Array.zeroCreate 0
    drawGeometry target program raster empty empty (Some image) geometry index first 4

let private capture (pixels: int64) (main: Target) (frame: int) : bool =
    readPixels main 0 0 4 4 (fun x y argb ->
        ptrWrite32 (pixels + int64 (((frame * 4 + y) * 4 + x) * 4)) (int argb))

/// Keeps the first failure; otherwise reports `failure` when a release was refused.
let private settle (code: int64) (released: bool) (failure: int64) : int64 =
    if code <> 0L then code
    elif released then 0L
    else failure

let private renderFrames (pixels: int64) (main: Target) (program: Program) (image: Texture) (alias: Target) (geometry: Geometry) (index: Indices) : int64 =
    // Frame 0: the uploaded texel.
    if not (clearAttachments main true 0xFF2040A0u true P.One) then 20L
    elif not (draw main program image geometry (Some index) 1) then 21L
    elif not (capture pixels main 0) then 22L
    // Frame 1: the texture has a new color, but equal depth fails Less.
    elif not (clear alias 0xFF863409u) then 23L
    elif not (updateSampler image false false true true) then 24L
    elif draw alias program image geometry (Some index) 1 then 25L
    elif not (draw main program image geometry (Some index) 1) then 26L
    elif not (capture pixels main 1) then 27L
    // Frame 2: with only depth cleared, the same draw shows the new color.
    elif not (clearAttachments main false 0u true P.One) then 28L
    elif not (draw main program image geometry (Some index) 1) then 29L
    elif not (capture pixels main 2) then 30L
    else 0L

let private withGeometry (pixels: int64) (main: Target) (program: Program) (image: Texture) (alias: Target) (geometry: Geometry) : int64 =
    // Element 0 is a decoy that only a draw ignoring `first` would use.
    let data: int64 = pixels + 16L
    ptrWrite16 data 0
    ptrWrite16 (data + 2L) 0
    ptrWrite16 (data + 4L) 1
    ptrWrite16 (data + 6L) 2
    ptrWrite16 (data + 8L) 3
    match indices 5 data with
    | None -> 15L
    | Some index ->
        let rendered: int64 = renderFrames pixels main program image alias geometry index
        let released: bool = destroyIndices index
        let code: int64 = settle rendered released 40L
        if code <> 0L then code
        elif draw main program image geometry (Some index) 1 then 41L
        elif destroyIndices index then 42L
        else 0L

let private withAlias (pixels: int64) (main: Target) (program: Program) (image: Texture) (alias: Target) : int64 =
    match geometry 4 corner with
    | None -> 14L
    | Some vertices ->
        let used: int64 = withGeometry pixels main program image alias vertices
        let released: bool = destroyGeometry vertices
        let code: int64 = settle used released 43L
        if code <> 0L then code
        elif draw main program image vertices None 0 then 44L
        elif destroyGeometry vertices then 45L
        else 0L

let private withTexture (pixels: int64) (main: Target) (program: Program) (image: Texture) : int64 =
    match textureTarget image with
    | None -> 13L
    | Some alias ->
        let code: int64 = withAlias pixels main program image alias
        let released: bool = destroy alias
        settle code released 46L

let private withProgram (pixels: int64) (main: Target) (program: Program) : int64 =
    match texture 1 1 pixels false false false false with
    | None -> 12L
    | Some image ->
        let code: int64 = withTexture pixels main program image
        let released: bool = destroyTexture image
        settle code released 47L

let private withMain (pixels: int64) (main: Target) : int64 =
    match programResources (vertexKernel ()) (fragmentKernel ()) 0 0 true with
    | None -> 11L
    | Some program ->
        let code: int64 = withProgram pixels main program
        let released: bool = destroyProgram program
        settle code released 48L

/// `pixels` holds one RGBA texel on entry and three 4x4 ARGB frames on success. Returns 0 or the failed step.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "graphics_resources")>]
let exercise (pixels: int64) : int64 =
    if pixels = 0L then 1L
    else
        match create 4 4 with
        | None -> 10L
        | Some main ->
            let code: int64 = withMain pixels main
            let released: bool = destroy main
            settle code released 49L
