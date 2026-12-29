/// An enamelled torus knot as Render/1 frames. The first frame uploads the mesh, shaders
/// and pipeline; later ones only write 48 bytes of uniforms and draw again. All vertex
/// transformation, depth testing and shading happens on the GPU.
///
/// Compiled by rbtc for the guest and by .NET for tests: arrays, integers and loops only.
/// rbt-gpu's Render/Portable.fs must be compiled first.
module OrbitScene

open Rbt.Gpu.Render.Portable

// --- fixed point --------------------------------------------------------------

/// 1.0 in fixed point. Products of two values, and small sums of them, fit an int64.
let private Unit = 268435456L // 2^28

let private mul (a: int64) (b: int64) : int64 = a * b / Unit

/// Angle units in a circle: divisible by 360, by Rings and by Sides.
let private Circle = 40320
let private Quarter = 10080
let private Degree = 112

/// Sine by its Taylor series in quarter turns, accurate to about 2^-24.
let private sine (angle: int) : int64 =
    let mutable a = angle % Circle
    if a < 0 then a <- a + Circle
    let negative = a >= 2 * Quarter
    if negative then a <- a - 2 * Quarter
    if a > Quarter then a <- 2 * Quarter - a
    let t = int64 a * Unit / int64 Quarter
    let u = mul t t
    let c9 = 43068L - mul u 966L
    let c7 = 1256749L - mul u c9
    let c5 = 21392326L - mul u c7
    let c3 = 173399667L - mul u c5
    let s = mul t (421657428L - mul u c3)
    if negative then 0L - s else s

let private cosine (angle: int) : int64 = sine (angle + Quarter)

/// Integer square root by Newton's method, starting from any value above the root.
let private squareRoot (n: int64) (above: int64) : int64 =
    let mutable x = above
    let mutable next = (x + n / x) / 2L
    while next < x do
        x <- next
        next <- (x + n / x) / 2L
    x

let private bitsOf (value: int64) : int = ratio value Unit

// --- mesh ---------------------------------------------------------------------

// The knot winds twice around a torus and three times through it:
//   (rho cos 2t, rho sin 2t, sin 3t), where rho = 2 + cos 3t.
let private Rings = 128
let private Sides = 14
/// Radius of the tube, 0.52. The whole object is within 2 + 1 + 0.52 of its center.
let private Tube = 139586437L

/// Position (3 floats), normal and occlusion (unorm8x4), color and band (unorm8x4).
let private VertexBytes = 20
let private VertexTotal = 35840 // Rings * Sides * VertexBytes
let private IndexCount = 10752 // Rings * Sides * 6
let private IndexTotal = 21504
let private UniformTotal = 48

/// A component of a unit vector, from -1 .. 1 to 0 .. 255.
let private normalByte (value: int64) : int =
    let b = int (((value + Unit) * 255L + Unit) / (2L * Unit))
    if b < 0 then 0 elif b > 255 then 255 else b

let private writeVertices (w: Writer) : unit =
    for ring = 0 to Rings - 1 do
        let t = ring * (Circle / Rings)
        let c2 = cosine (2 * t)
        let s2 = sine (2 * t)
        let c3 = cosine (3 * t)
        let s3 = sine (3 * t)
        let rho = 2L * Unit + c3
        // In the basis (radial, tangential, axial), N = (c3, 0, s3) is normal to the
        // torus, so also to the knot. The other normal is the tangent times N, which is
        // (2 rho s3, 3, -2 rho c3) / length. This frame closes without a twist.
        let length = squareRoot (9L * Unit * Unit + 4L * rho * rho) (8L * Unit)
        let br = mul (2L * rho) s3 * Unit / length
        let bt = 3L * Unit * Unit / length
        let bz = 0L - mul (2L * rho) c3 * Unit / length
        // Bands of 16 rings alternate in color. The rings at both ends of a band are
        // marked: the shader covers the change of color between them with ivory.
        let place = ring % 16
        let marked = if place = 0 || place = 15 then 255 else 0
        let teal = (ring / 16) % 2 = 0
        for side = 0 to Sides - 1 do
            let angle = side * (Circle / Sides)
            let c = cosine angle
            let s = sine angle
            let nr = mul c c3 + mul s br
            let nt = mul s bt
            let nz = mul c s3 + mul s bz
            let pr = rho + mul Tube nr
            let pt = mul Tube nt
            u32 w (bitsOf (mul pr c2 - mul pt s2))
            u32 w (bitsOf (mul pr s2 + mul pt c2))
            u32 w (bitsOf (s3 + mul Tube nz))
            u8 w (normalByte (mul nr c2 - mul nt s2))
            u8 w (normalByte (mul nr s2 + mul nt c2))
            u8 w (normalByte nz)
            // The side that faces the opposite strand receives less light.
            u8 w (135 + int ((c + Unit) * 120L / (2L * Unit)))
            u8 w (if teal then 4 else 252)
            u8 w (if teal then 190 else 146)
            u8 w (if teal then 184 else 24)
            u8 w marked

let private u16 (w: Writer) (value: int) : unit =
    u8 w value
    u8 w (value >>> 8)

let private writeIndices (w: Writer) : unit =
    for ring = 0 to Rings - 1 do
        let here = ring * Sides
        let next = ((ring + 1) % Rings) * Sides
        for side = 0 to Sides - 1 do
            let after = (side + 1) % Sides
            u16 w (here + side)
            u16 w (next + side)
            u16 w (next + after)
            u16 w (here + side)
            u16 w (next + after)
            u16 w (here + after)

// --- uniforms -----------------------------------------------------------------

/// The rotation about axis 0, 1 or 2, as rows. Entries fit an int.
let private rotationAbout (axis: int) (angle: int) : int[] =
    let m = Array.zeroCreate<int> 9
    let i = (axis + 1) % 3
    let j = (axis + 2) % 3
    let c = int (cosine angle)
    let s = int (sine angle)
    m.[axis * 4] <- int Unit
    m.[i * 4] <- c
    m.[j * 4] <- c
    m.[i * 3 + j] <- 0 - s
    m.[j * 3 + i] <- s
    m

let private product (a: int[]) (b: int[]) : int[] =
    let m = Array.zeroCreate<int> 9
    for row = 0 to 2 do
        for column = 0 to 2 do
            let mutable sum = 0L
            for k = 0 to 2 do
                sum <- sum + int64 a.[row * 3 + k] * int64 b.[k * 3 + column]
            m.[row * 3 + column] <- int (sum / Unit)
    m

/// Three rows of the object's rotation. Their fourth components are the horizontal and
/// vertical focal lengths and the distance of the camera.
let private writeUniforms (w: Writer) (width: int) (height: int) (rotation: int) (yaw: int) (pitch: int) : unit =
    // Spin about the knot's own axis, which leans out of the vertical; then orbit.
    let spin = rotationAbout 2 ((rotation % 360) * Degree)
    let lean = rotationAbout 0 (-55 * Degree)
    let turn = rotationAbout 1 ((20 + yaw % 360) * Degree)
    let tilt = rotationAbout 0 ((20 + pitch % 360) * Degree)
    let m = product tilt (product turn (product lean spin))
    // At distance 9, a sphere around the object covers 92% of the smaller side with this
    // focal length. So the object stays inside at every angle.
    let smaller = int64 (if width < height then width else height)
    for row = 0 to 2 do
        for column = 0 to 2 do u32 w (bitsOf (int64 m.[row * 3 + column]))
        if row = 0 then u32 w (ratio (2165L * smaller) (1000L * int64 width))
        // Clip y points down.
        elif row = 1 then u32 w (ratio (-2165L * smaller) (1000L * int64 height))
        else u32 w (ratio 9L 1L)

// --- shader assembler ---------------------------------------------------------

/// Numbers values and counts instructions while they are written.
type private Shader =
    { Out: Writer
      Start: int
      /// Where the counts belong.
      Counts: int
      mutable Values: int
      mutable Instructions: int }

// Instructions and operators as encoded in RGIR, beyond those in Portable.
let private OpAdd = 0
let private OpSub = 1
let private OpMul = 2
let private OpMin = 17
let private OpMax = 18
let private OpDot = 19
let private OpSqrt = 3
let private OpNormalize = 30

/// Continue after the declaration of inputs and outputs.
let private beginInstructions (w: Writer) (start: int) (uniforms: bool) : Shader =
    if uniforms then
        u32 w 1
        u32 w 0 // Set
        u32 w 0 // Binding
        vec w 4
        u32 w 0 // No name
    else u32 w 0
    u32 w 0 // Buffers
    u32 w 0 // Textures
    let counts = w.At
    u32 w 0 // Values
    u32 w 0 // Shared bytes
    u32 w 0 // Instructions
    { Out = w; Start = start; Counts = counts; Values = 0; Instructions = 0 }

let private finishShader (s: Shader) : unit =
    let w = s.Out
    endShader w s.Start
    let finish = w.At
    w.At <- s.Counts
    u32 w s.Values
    u32 w 0
    u32 w (s.Instructions + 1) // With the return
    w.At <- finish

let private fresh (s: Shader) : int =
    let value = s.Values
    s.Values <- value + 1
    s.Instructions <- s.Instructions + 1
    value

let private sized (w: Writer) (size: int) : unit = if size = 1 then scalar w else vec w size

/// Componentwise on two operands of `size`; OpDot takes vectors and has size 1.
let private binary (s: Shader) (op: int) (size: int) (a: int) (b: int) : int =
    let v = fresh s
    u8 s.Out 1
    u32 s.Out v
    sized s.Out size
    u8 s.Out op
    u32 s.Out a
    u32 s.Out b
    v

let private unary (s: Shader) (op: int) (size: int) (a: int) : int =
    let v = fresh s
    u8 s.Out 2
    u32 s.Out v
    sized s.Out size
    u8 s.Out op
    u32 s.Out a
    v

/// The constant n / 1000.
let private milli (s: Shader) (n: int) : int =
    let v = fresh s
    constant s.Out v (ratio (int64 n) 1000L)
    v

let private triple (s: Shader) (x: int) (y: int) (z: int) : int =
    let v = fresh s
    u8 s.Out 5
    u32 s.Out v
    vec s.Out 3
    u32 s.Out 3
    u32 s.Out x
    u32 s.Out y
    u32 s.Out z
    v

let private quadruple (s: Shader) (x: int) (y: int) (z: int) (a: int) : int =
    let v = fresh s
    compose4 s.Out v x y z a
    v

/// A constant vector in thousandths.
let private milli3 (s: Shader) (x: int) (y: int) (z: int) : int =
    let a = milli s x
    let b = milli s y
    let c = milli s z
    triple s a b c

let private element (s: Shader) (vector: int) (index: int) : int =
    let v = fresh s
    extract s.Out v vector index
    v

let private input (s: Shader) (index: int) (size: int) : int =
    let v = fresh s
    loadInput s.Out v size index
    v

/// f32 or a vector at a byte offset in the uniform buffer.
let private uniform (s: Shader) (size: int) (offset: int) : int =
    let at = fresh s
    u8 s.Out 0
    u32 s.Out at
    u8 s.Out 0
    u8 s.Out 1 // i32
    u8 s.Out 1
    u32 s.Out offset
    let v = fresh s
    u8 s.Out 15
    u32 s.Out v
    sized s.Out size
    u32 s.Out 0 // Set
    u32 s.Out 0 // Binding
    u32 s.Out at
    v

let private output (s: Shader) (index: int) (value: int) : unit =
    s.Instructions <- s.Instructions + 1
    storeOutput s.Out index value

let private sum (s: Shader) (size: int) (a: int) (b: int) : int = binary s OpAdd size a b
let private times (s: Shader) (size: int) (a: int) (b: int) : int = binary s OpMul size a b
let private square (s: Shader) (a: int) : int = times s 1 a a

/// A vec3 times a scalar.
let private scale (s: Shader) (vector: int) (factor: int) : int =
    let factors = triple s factor factor factor
    times s 3 vector factors

/// The dot product of two vec3, or zero if it is negative.
let private facing (s: Shader) (a: int) (b: int) : int =
    let d = binary s OpDot 1 a b
    let zero = milli s 0
    binary s OpMax 1 d zero

/// (x - from) * slope, clamped to 0 .. 1. Parameters are in thousandths.
let private ramp (s: Shader) (x: int) (from: int) (slope: int) : int =
    let edge = milli s from
    let gain = milli s slope
    let over = binary s OpSub 1 x edge
    let raw = times s 1 over gain
    let zero = milli s 0
    let one = milli s 1000
    let low = binary s OpMax 1 raw zero
    binary s OpMin 1 low one

/// Interpolate between two vec3.
let private mix (s: Shader) (a: int) (b: int) (amount: int) : int =
    let change = binary s OpSub 3 b a
    let part = scale s change amount
    sum s 3 a part

// --- shaders ------------------------------------------------------------------

/// Rotate, project, and pass on view-space normal and position.
let private vertexShader (w: Writer) (id: int64) : unit =
    let start = beginShader w id StageVertex
    u32 w 3
    slot w 0 3
    slot w 1 4
    slot w 2 4
    u32 w 3
    slot w 0 4 // Color, band
    slot w 1 3 // Normal
    slot w 2 4 // Position, occlusion
    let s = beginInstructions w start true
    let position = input s 0 3
    let packed = input s 1 4
    let color = input s 2 4
    let row0 = uniform s 3 0
    let row1 = uniform s 3 16
    let row2 = uniform s 3 32
    let focalX = uniform s 1 12
    let focalY = uniform s 1 28
    let distance = uniform s 1 44

    let x = binary s OpDot 1 row0 position
    let y = binary s OpDot 1 row1 position
    let z = binary s OpDot 1 row2 position
    // The camera looks along -z. Depth runs from 0 at distance 4 to 1 at 14.
    let depth = binary s OpSub 1 distance z
    let clipX = times s 1 x focalX
    let clipY = times s 1 y focalY
    let depthScale = milli s 1400
    let depthOffset = milli s (-5600)
    let scaled = times s 1 depth depthScale
    let clipZ = sum s 1 scaled depthOffset
    let clip = quadruple s clipX clipY clipZ depth

    let px = element s packed 0
    let py = element s packed 1
    let pz = element s packed 2
    let occlusion = element s packed 3
    let biased = triple s px py pz
    let two = milli3 s 2000 2000 2000
    let one = milli3 s 1000 1000 1000
    let doubled = times s 3 biased two
    let normal = binary s OpSub 3 doubled one
    let nx = binary s OpDot 1 row0 normal
    let ny = binary s OpDot 1 row1 normal
    let nz = binary s OpDot 1 row2 normal
    let turned = triple s nx ny nz
    let view = quadruple s x y z occlusion

    s.Instructions <- s.Instructions + 1
    storePosition w clip
    output s 0 color
    output s 1 turned
    output s 2 view
    finishShader s

/// Enamel under studio lights that stay with the camera: a warm key light, a violet fill,
/// a cyan rim light from behind, and the reflection of a softbox.
let private fragmentShader (w: Writer) (id: int64) : unit =
    let start = beginShader w id StageFragment
    u32 w 3
    slot w 0 4
    slot w 1 3
    slot w 2 4
    u32 w 1
    slot w 0 4
    let s = beginInstructions w start false
    let color = input s 0 4
    let rawNormal = input s 1 3
    let place = input s 2 4

    let n = unary s OpNormalize 3 rawNormal
    let px = element s place 0
    let py = element s place 1
    let pz = element s place 2
    let occlusion = element s place 3
    let position = triple s px py pz
    let eye = milli3 s 0 0 9000
    let toEye = binary s OpSub 3 eye position
    let v = unary s OpNormalize 3 toEye

    // Enamel, then a dark line, then the ivory band. Squaring decodes display colors.
    let red = element s color 0
    let green = element s color 1
    let blue = element s color 2
    let band = element s color 3
    let enamel = triple s red green blue
    let line = milli3 s 60 75 140
    let ivory = milli3 s 970 925 810
    let inLine = ramp s band 300 9000
    let inIvory = ramp s band 520 9000
    let lined = mix s enamel line inLine
    let display = mix s lined ivory inIvory
    let albedo = times s 3 display display

    // Diffuse light. Directions are unit vectors toward each light.
    let key = milli3 s (-480) 680 555
    let keyColor = milli3 s 1200 1090 950
    let keyAmount = facing s n key
    let keyLight = scale s keyColor keyAmount
    let fill = milli3 s 720 (-320) 616
    let fillColor = milli3 s 130 170 400
    let fillAmount = facing s n fill
    let fillLight = scale s fillColor fillAmount
    let ground = milli3 s 35 42 85
    let sky = milli3 s 120 160 240
    let ny = element s n 1
    let upward = ramp s ny (-1000) 500
    let ambient = mix s ground sky upward
    let lights = sum s 3 keyLight fillLight
    let light = sum s 3 lights ambient
    let lit = times s 3 albedo light
    let diffuse = scale s lit occlusion

    // Specular highlight: a sharp core in a wide, faint sheen, by repeated squaring.
    let between = sum s 3 key v
    let h = unary s OpNormalize 3 between
    let nh = facing s n h
    let nh2 = square s nh
    let nh4 = square s nh2
    let nh8 = square s nh4
    let nh16 = square s nh8
    let nh32 = square s nh16
    let nh64 = square s nh32
    let nh128 = square s nh64
    let sheenAmount = milli s 130
    let sheen = times s 1 nh16 sheenAmount
    let coreAmount = milli s 1150
    let core = times s 1 nh128 coreAmount

    // The softbox is a range of heights in the reflected direction, 2 (n.v) n - v.
    let nv = facing s n v
    let vy = element s v 1
    let nvy = times s 1 nv ny
    let nvy2 = sum s 1 nvy nvy
    let mirrored = binary s OpSub 1 nvy2 vy
    let boxLow = ramp s mirrored 560 7000
    let boxHigh = ramp s mirrored 860 9000
    let boxShape = binary s OpSub 1 boxLow boxHigh
    let boxAmount = milli s 170
    let box = times s 1 boxShape boxAmount
    let gloss0 = sum s 1 sheen core
    let gloss1 = sum s 1 gloss0 box
    let gloss = times s 1 gloss1 occlusion
    let glossColor = milli3 s 1000 965 890
    let specular = scale s glossColor gloss

    // Rim light: strongest at grazing angles on the side away from the key light.
    let unity = milli s 1000
    let grazing = binary s OpSub 1 unity nv
    let grazing2 = square s grazing
    let grazing4 = square s grazing2
    let behind = milli3 s 620 520 (-588)
    let side = facing s n behind
    let sideGain = milli s 1500
    let sideBase = milli s 180
    let sided = times s 1 side sideGain
    let rimSide = sum s 1 sided sideBase
    let rimAmount = times s 1 grazing4 rimSide
    let rimColor = milli3 s 330 720 1250
    let rim = scale s rimColor rimAmount

    let surface = sum s 3 diffuse specular
    let total = sum s 3 surface rim
    let white = milli3 s 1000 1000 1000
    let limited = binary s OpMin 3 total white
    let shown = unary s OpSqrt 3 limited
    let r = element s shown 0
    let g = element s shown 1
    let b = element s shown 2
    let pixel = quadruple s r g b unity
    output s 0 pixel
    finishShader s

// --- commands -----------------------------------------------------------------

// Every handle exceeds the ones created before it. Each frame adds one command buffer.
let private ColorId = 1L
let private ColorViewId = 2L
let private DepthId = 3L
let private DepthViewId = 4L
let private VertexBufferId = 5L
let private IndexBufferId = 6L
let private UniformBufferId = 7L
let private VertexShaderId = 8L
let private FragmentShaderId = 9L
let private LayoutId = 10L
let private GroupId = 11L
let private PipelineId = 12L
let private FirstCommandsId = 100L

let private BufferIndex = 4
let private BufferUniform = 16
let private FormatDepth32Float = 10

let private command (w: Writer) (opcode: int) : unit =
    u8 w opcode
    u8 w (opcode >>> 8)
    w.Commands <- w.Commands + 1

let private createDepthTexture (w: Writer) (id: int64) (width: int) (height: int) : unit =
    command w 0x0005
    u64 w id
    u32 w width
    u32 w height
    u32 w 1 // Layers
    u32 w 1 // Mip levels
    u8 w 1 // D2
    u8 w FormatDepth32Float
    u32 w TextureRenderAttachment
    u32 w 0 // No label

/// Binding 0 is a uniform buffer, for vertex shaders.
let private createUniformGroup (w: Writer) : unit =
    command w 0x000E
    u64 w LayoutId
    u32 w 1
    u32 w 0 // Binding
    u32 w 1 // Vertex
    u8 w 0 // UniformBuffer
    u32 w 0 // No label
    command w 0x0010
    u64 w GroupId
    u64 w LayoutId
    u32 w 1
    u32 w 0 // Binding
    u8 w 0 // Buffer
    u64 w UniformBufferId
    u64 w 0L
    u64 w (int64 UniformTotal)
    u32 w 0 // No label

let private createDepthPipeline (w: Writer) : unit =
    beginPipeline w PipelineId LayoutId VertexShaderId VertexBytes 3
    vertexAttribute w 2 0 0 // Float32x3
    vertexAttribute w VertexUnorm8x4 12 1
    vertexAttribute w VertexUnorm8x4 16 2
    u8 w 1
    u64 w FragmentShaderId
    mainName w
    u32 w 1 // One target
    u8 w 2 // BGRA8Unorm
    u8 w 0 // No blending
    u32 w 15 // RGBA
    u8 w 3 // TriangleList
    u8 w 0 // CCW
    u8 w 0 // No culling
    u8 w 1 // Depth
    u8 w FormatDepth32Float
    u8 w 1 // Write
    u8 w 1 // Less
    u32 w 0 // No label

let private createResources (w: Writer) (width: int) (height: int) : unit =
    createTexture w ColorId width height (TextureRenderAttachment ||| TextureCopySrc) 0
    createView w ColorViewId ColorId
    createDepthTexture w DepthId width height
    createView w DepthViewId DepthId
    createBuffer w VertexBufferId VertexTotal (BufferCopyDst ||| BufferVertex)
    createBuffer w IndexBufferId IndexTotal (BufferCopyDst ||| BufferIndex)
    createBuffer w UniformBufferId UniformTotal (BufferCopyDst ||| BufferUniform)
    vertexShader w VertexShaderId
    fragmentShader w FragmentShaderId
    createUniformGroup w
    createDepthPipeline w
    writeBuffer w VertexBufferId 0
    writeBuffer w IndexBufferId 1

/// Clear to midnight blue and the far depth.
let private beginDepthPass (w: Writer) : unit =
    command w 0x0103
    u32 w 1
    u64 w ColorViewId
    u8 w 1 // Clear
    u8 w 0 // Store
    u32 w (ratio 10L 255L)
    u32 w (ratio 19L 255L)
    u32 w (ratio 46L 255L)
    u32 w One
    u8 w 1 // Depth
    u64 w DepthViewId
    u8 w 1 // Clear
    u8 w 1 // Discard
    u32 w One
    u8 w 0 // There is no stencil: load
    u8 w 1 // Discard
    u32 w 0
    u32 w 0 // No label

let private drawIndexed (w: Writer) : unit =
    command w 0x0205
    u64 w IndexBufferId
    u8 w 0 // Uint16
    u64 w 0L
    command w 0x020B
    u32 w IndexCount
    u32 w 1 // Instances
    u32 w 0 // First index
    u32 w 0 // Base vertex
    u32 w 0 // First instance

let private writeCommands (w: Writer) (serial: int) (width: int) (height: int) (count: int) : unit =
    beginCommands w count
    if serial = 1 then createResources w width height
    writeBuffer w UniformBufferId (if serial = 1 then 2 else 0)
    beginEncoder w
    beginDepthPass w
    setPipeline w PipelineId
    setGroup w GroupId
    setVertexBuffer w VertexBufferId
    drawIndexed w
    endRenderPass w
    submitEncoder w (FirstCommandsId + int64 serial)

/// Encode one frame, which presents a width x height BGRA8 texture. The lane must carry
/// only these frames, with serials from 1 without gaps and one size throughout: the first
/// frame creates what all others use. Angles are whole degrees. Positive yaw turns the
/// front to the right, and positive pitch turns it down.
///
/// Returns an empty array for a serial below 1 or a side outside 1 .. 4096.
let frame (serial: int) (width: int) (height: int) (rotation: int) (yaw: int) (pitch: int) : byte[] =
    if serial < 1 || width < 1 || width > 4096 || height < 1 || height > 4096 then Array.zeroCreate<byte> 0
    else
        let measure = newWriter (Array.zeroCreate<byte> 0)
        writeCommands measure serial width height 0
        let first = serial = 1
        let grants = if first then 3 else 1
        let mesh = if first then VertexTotal + IndexTotal else 0
        let size = envelopeBytes ColorId grants + measure.At + mesh + UniformTotal
        let w = newWriter (Array.zeroCreate<byte> ((size + 3) / 4 * 4))
        beginEnvelope w measure.At grants ColorId
        if first then
            u32 w VertexTotal
            u32 w IndexTotal
        u32 w UniformTotal
        writeCommands w serial width height measure.Commands
        if first then
            writeVertices w
            writeIndices w
        writeUniforms w width height rotation yaw pitch
        w.Data
