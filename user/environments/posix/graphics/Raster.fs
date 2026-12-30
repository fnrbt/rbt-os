/// GLES2 depth, culling, blending, clears and primitive assembly for the current context.
/// Entry points are no-ops without a binding and validate before changing any state.
module PosixRaster

open PosixGlesState

let private invalidEnum = 0x0500
let private invalidValue = 0x0501
let private invalidOperation = 0x0502
let private outOfMemory = 0x0505

let private maxInt = 0x7FFFFFFF

let private cullFaceCap = 0x0B44
let private depthTestCap = 0x0B71
let private blendCap = 0x0BE2

let private srcAlphaSaturate = 0x0308

let private front = 0x0404
let private back = 0x0405
let private frontAndBack = 0x0408
let private clockwise = 0x0900
let private counterClockwise = 0x0901

let private points = 0
let private lines = 1
let private lineLoop = 2
let private triangles = 4
let private triangleStrip = 5
let private triangleFan = 6

/// Valid GLES2 capabilities this subset cannot render.
let private isUnsupportedCap (cap: int) : bool =
    cap = 0x0BD0      // DITHER
    || cap = 0x8037   // POLYGON_OFFSET_FILL
    || cap = 0x809E   // SAMPLE_ALPHA_TO_COVERAGE
    || cap = 0x80A0   // SAMPLE_COVERAGE
    || cap = 0x0C11   // SCISSOR_TEST
    || cap = 0x0B90   // STENCIL_TEST

let private setCap (cap: int) (enabled: bool) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state = binding.State
        if cap = depthTestCap then state.DepthTest <- enabled
        elif cap = cullFaceCap then state.CullEnabled <- enabled
        elif cap = blendCap then state.BlendEnabled <- enabled
        elif isUnsupportedCap cap then error state invalidOperation
        else error state invalidEnum

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glEnable")>]
let glEnable (cap: int) : unit = setCap cap true

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDisable")>]
let glDisable (cap: int) : unit = setCap cap false

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDepthFunc")>]
let glDepthFunc (func: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        // NEVER 0x200 through ALWAYS 0x207.
        if func >= 0x0200 && func <= 0x0207 then binding.State.DepthFunc <- func
        else error binding.State invalidEnum

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDepthMask")>]
let glDepthMask (flag: byte) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> binding.State.DepthMask <- (flag <> 0uy)

/// Factors accepted for both source and destination.
let private isBlendFactor (factor: int) : bool =
    factor = 0 || factor = 1
    || (factor >= 0x0300 && factor <= 0x0307)   // SRC_COLOR .. ONE_MINUS_DST_COLOR
    || (factor >= 0x8001 && factor <= 0x8004)   // CONSTANT_COLOR .. ONE_MINUS_CONSTANT_ALPHA

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glBlendFunc")>]
let glBlendFunc (src: int) (dst: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state = binding.State
        if not (isBlendFactor dst) || not (isBlendFactor src || src = srcAlphaSaturate) then
            error state invalidEnum
        elif src = srcAlphaSaturate then
            // Valid GLES2, but the portable renderer has no such factor.
            error state invalidOperation
        else
            state.BlendSrc <- src
            state.BlendDst <- dst

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glClearDepthf")>]
let glClearDepthf (value: float32) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        // NaN fails both comparisons and becomes 0.
        binding.State.ClearDepth <-
            (if value >= 1.0f then 1.0f
             elif value > 0.0f then value
             else 0.0f)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glCullFace")>]
let glCullFace (mode: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        if mode = front || mode = back || mode = frontAndBack then binding.State.CullFace <- mode
        else error binding.State invalidEnum

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glFrontFace")>]
let glFrontFace (mode: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        if mode = clockwise || mode = counterClockwise then binding.State.FrontFace <- mode
        else error binding.State invalidEnum

/// [0, 1] mapped to 0..2147483647, nearest.
let private normalizedInt (value: float32) : int =
    if value >= 1.0f then maxInt
    else
        let scaled : float32 = value * 2147483648.0f
        // From 2^23 a float32 is already integral, and adding a half could round it up.
        if scaled >= 8388608.0f then int scaled else int (scaled + 0.5f)

/// Scalar raster state for glGetIntegerv; -1 marks a name this module does not own.
let getInteger (state: State) (name: int) : int =
    if name = cullFaceCap then (if state.CullEnabled then 1 else 0)
    elif name = 0x0B45 then state.CullFace                      // CULL_FACE_MODE
    elif name = 0x0B46 then state.FrontFace                     // FRONT_FACE
    elif name = depthTestCap then (if state.DepthTest then 1 else 0)
    elif name = blendCap then (if state.BlendEnabled then 1 else 0)
    elif name = 0x80C9 || name = 0x80CB then state.BlendSrc     // BLEND_SRC_RGB, BLEND_SRC_ALPHA
    elif name = 0x80C8 || name = 0x80CA then state.BlendDst     // BLEND_DST_RGB, BLEND_DST_ALPHA
    elif name = 0x0B72 then (if state.DepthMask then 1 else 0)  // DEPTH_WRITEMASK
    elif name = 0x0B73 then normalizedInt state.ClearDepth      // DEPTH_CLEAR_VALUE
    elif name = 0x0B74 then state.DepthFunc                     // DEPTH_FUNC
    else -1

/// Exact IEEE 754 bits of a value in [0, 1]. Doubling is lossless, and stopping at exponent 1
/// leaves subnormals below 1.0, so the same sum encodes them without an implicit bit.
let private unitBits (value: float32) : int =
    if value >= 1.0f then 0x3F800000
    elif value > 0.0f then
        let mutable scaled : float32 = value
        let mutable exponent : int = 127
        while scaled < 1.0f && exponent > 1 do
            scaled <- scaled * 2.0f
            exponent <- exponent - 1
        ((exponent - 1) <<< 23) + int (scaled * 8388608.0f)
    else 0

/// Clears an already validated draw target. The depth mask applies even with depth testing off.
let clear (state: State) (target: EnvGraphics.Target) (depthBits: int) (mask: int) : unit =
    // COLOR 0x4000, STENCIL 0x400, DEPTH 0x100. Clearing an absent buffer has no effect.
    if (mask &&& ~~~0x4500) <> 0 then error state invalidValue
    else
        let color = (mask &&& 0x4000) <> 0
        let depth = (mask &&& 0x0100) <> 0 && depthBits > 0 && state.DepthMask
        if color || depth then
            let clearDepth = unitBits state.ClearDepth
            if not (EnvGraphics.clearAttachments target color state.Clear depth clearDepth) then
                error state outOfMemory

/// Source vertices a draw consumes; 0 when it is invalid (error recorded) or has no primitive.
let drawCount (state: State) (mode: int) (first: int) (count: int) : int =
    if mode < 0 || mode > triangleFan then
        error state invalidEnum
        0
    elif first < 0 || count < 0 then
        error state invalidValue
        0
    elif mode = points then
        // Points are valid GLES2 but unsupported.
        error state invalidOperation
        0
    elif mode < triangles then
        if count < 2 then 0
        elif mode = lines then count - count % 2
        elif mode = lineLoop && count = maxInt then
            // The closing vertex would overflow the submitted count.
            error state outOfMemory
            0
        else count
    elif count < 3 then 0
    elif mode = triangles then count - count % 3
    elif mode = triangleFan && count - 2 > maxInt / 3 then
        error state outOfMemory
        0
    else count

/// Vertices submitted for `count` source vertices: fans expand to a list, loops to a closed
/// strip, and strips stay native.
let outputCount (mode: int) (count: int) : int =
    if mode = triangleFan && count >= 3 then 3 * (count - 2)
    elif mode = lineLoop && count >= 2 then count + 1
    else count

/// Source vertex, relative to `first`, of submitted vertex i; `count` is the drawCount result.
/// A loop ends on vertex 0 again. Fan triangle t is (0, t + 1, t + 2), which keeps the winding
/// and the last-vertex convention.
let sourceIndex (mode: int) (count: int) (i: int) : int =
    if mode = lineLoop then (if i = count then 0 else i)
    elif mode <> triangleFan then i
    else
        let corner : int = i % 3
        if corner = 0 then 0 else i / 3 + corner

/// Whether every triangle is culled; the caller skips the draw after validating it.
/// Lines are never culled.
let cullAll (state: State) (mode: int) : bool =
    mode >= triangles && state.CullEnabled && state.CullFace = frontAndBack

/// Renderer code of a stored blend factor. The blend color is always GL's default (0, 0, 0, 0),
/// so constant factors fold to zero and their complements to one.
let private blendCode (factor: int) : int =
    if factor >= 0x8001 then (if factor = 0x8001 || factor = 0x8003 then 0 else 1)
    elif factor >= 0x0306 then factor - 0x0300      // DST_COLOR, ONE_MINUS_DST_COLOR: 6, 7
    elif factor >= 0x0304 then factor - 0x0304 + 8  // DST_ALPHA, ONE_MINUS_DST_ALPHA: 8, 9
    elif factor >= 0x0300 then factor - 0x0300 + 2  // SRC_COLOR .. ONE_MINUS_SRC_ALPHA: 2 .. 5
    else factor                                     // ZERO, ONE

/// Fixed-function state for one draw. Cull has no both-faces code: see cullAll.
let pipeline (state: State) (mode: int) (depthBits: int) (framebuffer: bool) : EnvGraphics.Raster =
    let depth = state.DepthTest && depthBits > 0
    // The native portable viewport has +Y down. For the default target RGIR flips clip Y to store
    // rows top-down, which keeps GL winding; an FBO stores GL row zero (the bottom) first with
    // clip Y unchanged, so its winding appears reversed and Front must be inverted.
    let frontFace = if framebuffer then counterClockwise else clockwise
    // Culling applies to polygons only.
    let cull : int =
        if mode < triangles || not state.CullEnabled then 0
        elif state.CullFace = front then 1
        elif state.CullFace = back then 2
        else 0
    // Line list 1, line strip 2, triangle list 3, triangle strip 4.
    let topology : int =
        if mode = lines then 1
        elif mode < triangles then 2
        elif mode = triangleStrip then 4
        else 3
    { Cull = cull
      Front = (if state.FrontFace = frontFace then 1 else 0)
      Depth = (if depth then state.DepthFunc - 0x0200 else -1)
      DepthWrite = (depth && state.DepthMask)
      Topology = topology
      SrcBlend = (if state.BlendEnabled then blendCode state.BlendSrc else -1)
      DstBlend = (if state.BlendEnabled then blendCode state.BlendDst else -1) }
