/// Vulkan 1.0 shader modules, pipeline layouts and graphics pipelines.
///
/// Structure offsets are the Khronos LP64 layouts. The accepted pipelines are
/// exactly what EnvGraphics can execute; any other state is rejected. There are
/// three vertex inputs: float4 position with unorm8 color, float4 position with
/// float4 color, and none at all (procedural, driven by VertexIndex and
/// descriptors). Only the last two can be used with a depth attachment.
module VulkanPipeline

open EnvironmentRuntime
open VulkanCore

/// Stride, Position and Color are 0 when Procedural is set. Width and Height come
/// from whichever of viewport and scissor is static, and are 0 when both are
/// dynamic. Depth means LESS testing with writes against the pass attachment.
type Pipeline =
    { Program: EnvGraphics.Program
      Stride: int
      Position: int
      Color: int
      Width: int
      Height: int
      Depth: bool
      FloatColor: bool
      Procedural: bool
      DynamicViewport: bool
      DynamicScissor: bool
      mutable Live: bool }

type ShaderSlot =
    { ShaderId: int64
      Shader: VulkanShader.Shader }

type PipelineSlot =
    { PipelineId: int64
      State: Pipeline }

type VertexLayout =
    { VertexStride: int
      PositionOffset: int
      ColorOffset: int
      ColorIsFloat: bool
      NoInputs: bool }

type Extent =
    { ExtentWidth: int
      ExtentHeight: int }

type DynamicStates =
    { ViewportDynamic: bool
      ScissorDynamic: bool }

let errorHostMemory: int64 = -1L
let errorInitialization: int64 = -3L
let errorDeviceLost: int64 = -4L
let errorFeature: int64 = -8L

let shaderLimit: int = 128
let layoutLimit: int = 128
let pipelineLimit: int = 128

let stageVertex: int = 1
let stageFragment: int = 16

/// Uniform words a procedural vertex shader may address. The bytes really bound
/// are supplied, and checked, at each draw.
let proceduralUniformWords: int = 1024

let makeShaderTable (count: int) : ShaderSlot option[] =
    let table: ShaderSlot option[] = Array.zeroCreate<ShaderSlot option> count
    for index in 0 .. count - 1 do
        table.[index] <- None
    table

let makePipelineTable (count: int) : PipelineSlot option[] =
    let table: PipelineSlot option[] = Array.zeroCreate<PipelineSlot option> count
    for index in 0 .. count - 1 do
        table.[index] <- None
    table

let shaders: ShaderSlot option[] = makeShaderTable shaderLimit
let pipelines: PipelineSlot option[] = makePipelineTable pipelineLimit

/// Pipeline layout handles. 0 is free.
let layouts: int64[] = Array.zeroCreate<int64> layoutLimit

/// Whether the layout in the same slot has the one supported descriptor set.
/// Otherwise it is empty. All set layouts are identical, so none is retained and
/// the application may destroy its own after creating the pipeline layout.
let layoutDescriptors: bool[] = Array.zeroCreate<bool> layoutLimit

// ---------------------------------------------------------------------------
// Tables
// ---------------------------------------------------------------------------

let freeShaderSlot () : int =
    let mutable found: int = -1
    let mutable index: int = 0
    while found < 0 && index < shaderLimit do
        match shaders.[index] with
        | None -> found <- index
        | Some _ -> ()
        index <- index + 1
    found

let freePipelineSlot () : int =
    let mutable found: int = -1
    let mutable index: int = 0
    while found < 0 && index < pipelineLimit do
        match pipelines.[index] with
        | None -> found <- index
        | Some _ -> ()
        index <- index + 1
    found

/// Slot holding the given pipeline handle, or -1.
let pipelineSlot (id: int64) : int =
    let mutable found: int = -1
    let mutable index: int = 0
    while found < 0 && index < pipelineLimit do
        match pipelines.[index] with
        | Some entry ->
            if entry.PipelineId = id then
                found <- index
        | None -> ()
        index <- index + 1
    found

/// Slot holding the given layout handle, or the first free slot for 0.
let layoutSlot (id: int64) : int =
    let mutable found: int = -1
    let mutable index: int = 0
    while found < 0 && index < layoutLimit do
        if layouts.[index] = id then
            found <- index
        index <- index + 1
    found

/// True when the pipeline layout is live and has the supported descriptor set.
let descriptorLayout (id: int64) : bool =
    if id = 0L then
        false
    else
        let slot: int = layoutSlot id
        if slot < 0 then false else layoutDescriptors.[slot]

let getShader (id: int64) : VulkanShader.Shader option =
    let mutable result: VulkanShader.Shader option = None
    for index in 0 .. shaderLimit - 1 do
        match shaders.[index] with
        | Some slot ->
            if slot.ShaderId = id then
                result <- Some slot.Shader
        | None -> ()
    result

let getPipeline (id: int64) : Pipeline option =
    let mutable result: Pipeline option = None
    for index in 0 .. pipelineLimit - 1 do
        match pipelines.[index] with
        | Some slot ->
            if slot.PipelineId = id then
                result <- Some slot.State
        | None -> ()
    result

/// Objects stay live if destruction races native work or passes callbacks,
/// which no object here can have been created with.
let canDestroy (device: int64) (allocator: int64) : bool =
    validDevice device && not busy && allocator = 0L

/// Release a native program. A failed release means the render service can no
/// longer be trusted, so the device is lost.
let releaseProgram (program: EnvGraphics.Program) : unit =
    busy <- true
    let released: bool = EnvGraphics.destroyProgram program
    if not released then
        lost <- true
    busy <- false

// ---------------------------------------------------------------------------
// Create-info validation
// ---------------------------------------------------------------------------

let validHeader (addr: int64) (stype: int) : bool =
    addr <> 0L && header addr stype

/// IEEE-754 single zero of either sign.
let floatIsZero (bits: int) : bool =
    (bits &&& 0x7FFFFFFF) = 0

let floatIsOne (bits: int) : bool =
    bits = 0x3F800000

/// Decode a positive, exactly integral IEEE-754 single below 2^24.
/// Returns 0 for every other value, including negatives, infinities and NaN.
let extent (bits: int) : int =
    if bits <= 0 then
        0
    else
        let exponent: int = bits >>> 23
        if exponent < 127 || exponent > 150 then
            0
        else
            let significand: int = (bits &&& 0x7FFFFF) ||| 0x800000
            let shift: int = 150 - exponent
            let whole: int = significand >>> shift
            if (whole <<< shift) = significand then whole else 0

/// VkPipelineShaderStageCreateInfo (48 bytes) for a stage, or 0 if it is
/// absent or uses unsupported state.
let findStage (info: int64) (stage: int) : int64 =
    let stages: int64 = p info 24
    let mutable found: int64 = 0L
    if r info 20 = 2 && stages <> 0L then
        for index in 0 .. 1 do
            let entry: int64 = stages + int64 (index * 48)
            if validHeader entry 18
               && r entry 16 = 0
               && r entry 20 = stage
               && p entry 32 <> 0L
               && p entry 40 = 0L then
                found <- entry
    found

/// One per-vertex binding holding a float4 position at location 0 and a unorm8 or
/// float4 color at location 1.
let readInterleaved (state: int64) : VertexLayout option =
    if r state 20 <> 1 || r state 32 <> 2 then
        None
    else
        let binding: int64 = p state 24
        let attributes: int64 = p state 40
        if binding = 0L || attributes = 0L then
            None
        else
            let stride: int = r binding 4
            let mutable position: int = -1
            let mutable color: int = -1
            let mutable colorIsFloat: bool = false
            for index in 0 .. 1 do
                let entry: int64 = attributes + int64 (index * 16)
                let location: int = r entry 0
                let format: int = r entry 8
                let offset: int = r entry 12
                if r entry 4 = 0 && offset >= 0 && offset <= 2047 then
                    // VK_FORMAT_R32G32B32A32_SFLOAT
                    if location = 0 && format = 109 then
                        position <- offset
                    // VK_FORMAT_R8G8B8A8_UNORM
                    elif location = 1 && format = 37 then
                        color <- offset
                        colorIsFloat <- false
                    elif location = 1 && format = 109 then
                        color <- offset
                        colorIsFloat <- true
            let colorBytes: int = if colorIsFloat then 16 else 4
            if r binding 0 <> 0 || r binding 8 <> 0 then
                None
            elif stride <= 0 || stride > 2048 || (stride &&& 3) <> 0 then
                None
            elif position < 0 || (position &&& 3) <> 0 || position + 16 > stride then
                None
            elif color < 0 || color + colorBytes > stride then
                None
            elif colorIsFloat && (color &&& 3) <> 0 then
                None
            else
                let layout: VertexLayout =
                    { VertexStride = stride
                      PositionOffset = position
                      ColorOffset = color
                      ColorIsFloat = colorIsFloat
                      NoInputs = false }
                Some layout

let readVertexLayout (state: int64) : VertexLayout option =
    if not (validHeader state 19) || r state 16 <> 0 then
        None
    elif r state 20 = 0 && r state 32 = 0 then
        let layout: VertexLayout =
            { VertexStride = 0
              PositionOffset = 0
              ColorOffset = 0
              ColorIsFloat = false
              NoInputs = true }
        Some layout
    else
        readInterleaved state

/// VkPipelineDynamicStateCreateInfo naming viewport and scissor at most once
/// each. Every other dynamic state is rejected.
let readDynamicStates (state: int64) : DynamicStates option =
    let mutable supported: bool = true
    let mutable viewport: bool = false
    let mutable scissor: bool = false
    if state <> 0L then
        if not (validHeader state 27) || r state 16 <> 0 then
            supported <- false
        else
            let count: int = r state 20
            let entries: int64 = p state 24
            if count < 0 || count > 2 || (count > 0 && entries = 0L) then
                supported <- false
            else
                for index in 0 .. count - 1 do
                    let entry: int = r entries (index * 4)
                    if entry = 0 && not viewport then
                        viewport <- true
                    elif entry = 1 && not scissor then
                        scissor <- true
                    else
                        supported <- false
    if supported then
        let states: DynamicStates =
            { ViewportDynamic = viewport
              ScissorDynamic = scissor }
        Some states
    else
        None

let makeExtent (width: int) (height: int) : Extent option =
    let limit: int = maxDim ()
    if width <= 0 || width > limit || height <= 0 || height > limit then
        None
    else
        let area: Extent =
            { ExtentWidth = width
              ExtentHeight = height }
        Some area

/// VkViewport at the origin with the full 0 to 1 depth range.
let readViewport (viewport: int64) : Extent option =
    if viewport = 0L then
        None
    elif not (floatIsZero (r viewport 0)) || not (floatIsZero (r viewport 4)) then
        None
    elif not (floatIsZero (r viewport 16)) || not (floatIsOne (r viewport 20)) then
        None
    else
        makeExtent (extent (r viewport 8)) (extent (r viewport 12))

/// VkRect2D at the origin.
let readScissor (scissor: int64) : Extent option =
    if scissor = 0L then
        None
    elif r scissor 0 <> 0 || r scissor 4 <> 0 then
        None
    else
        makeExtent (r scissor 8) (r scissor 12)

/// Static viewport and scissor, which must cover the same area.
let readStaticExtent (state: int64) : Extent option =
    match readViewport (p state 24) with
    | None -> None
    | Some viewport ->
        match readScissor (p state 40) with
        | None -> None
        | Some scissor ->
            if scissor.ExtentWidth = viewport.ExtentWidth
               && scissor.ExtentHeight = viewport.ExtentHeight then
                Some viewport
            else
                None

/// Area fixed by the static part of the viewport state, or 0 by 0 when all of it
/// is dynamic. Vulkan ignores the array pointer of a dynamic state, not its count.
let readExtent (state: int64) (states: DynamicStates) : Extent option =
    if not (validHeader state 22) then
        None
    elif r state 16 <> 0 || r state 20 <> 1 || r state 32 <> 1 then
        None
    elif states.ViewportDynamic && states.ScissorDynamic then
        let unset: Extent =
            { ExtentWidth = 0
              ExtentHeight = 0 }
        Some unset
    elif states.ViewportDynamic then
        readScissor (p state 40)
    elif states.ScissorDynamic then
        readViewport (p state 24)
    else
        readStaticExtent state

/// Triangle list without primitive restart.
let assemblySupported (state: int64) : bool =
    validHeader state 20
    && r state 16 = 0
    && r state 20 = 3
    && r state 24 = 0

/// Filled, unculled, no depth clamp, discard or bias, unit line width.
let rasterizationSupported (state: int64) : bool =
    validHeader state 23
    && r state 16 = 0
    && r state 20 = 0
    && r state 24 = 0
    && r state 28 = 0
    && r state 32 = 0
    && (r state 36 = 0 || r state 36 = 1)
    && r state 40 = 0
    && floatIsOne (r state 56)

/// One sample, not masked off, with no sample shading or alpha conversion.
let multisampleSupported (state: int64) : bool =
    if not (validHeader state 24) then
        false
    elif r state 16 <> 0 || r state 20 <> 1 || r state 24 <> 0 then
        false
    elif r state 40 <> 0 || r state 44 <> 0 then
        false
    else
        let mask: int64 = p state 32
        mask = 0L || (r mask 0 &&& 1) = 1

/// One attachment, blending and logic op disabled, all RGBA channels written.
let blendSupported (state: int64) : bool =
    if not (validHeader state 26) then
        false
    elif r state 16 <> 0 || r state 20 <> 0 || r state 28 <> 1 then
        false
    else
        let attachment: int64 = p state 32
        attachment <> 0L && r attachment 0 = 0 && r attachment 28 = 15

/// With a depth attachment: test and write enabled, compare LESS, no bounds or
/// stencil test. Without one, no depth state may be given.
let depthSupported (state: int64) (depth: bool) : bool =
    if not depth then
        state = 0L
    else
        validHeader state 25
        && r state 16 = 0
        && r state 20 = 1
        && r state 24 = 1
        && r state 28 = 1
        && r state 32 = 0
        && r state 36 = 0

/// Fixed-function state of a VkGraphicsPipelineCreateInfo, except viewport and
/// dynamic state. Tessellation state is not examined: Vulkan ignores it without
/// tessellation stages.
let fixedStateSupported (info: int64) (depth: bool) : bool =
    // Only the DISABLE_OPTIMIZATION and ALLOW_DERIVATIVES hints are accepted.
    (r info 16 &&& ~~~3) = 0
    && r info 120 = 0
    && depthSupported (p info 80) depth
    && assemblySupported (p info 40)
    && rasterizationSupported (p info 64)
    && multisampleSupported (p info 72)
    && blendSupported (p info 88)

let layoutExists (id: int64) : bool =
    id <> 0L && layoutSlot id >= 0

/// Procedural shaders need the descriptor set in their pipeline layout. Packed
/// colors have no depth path.
let vertexSupported (vertex: VertexLayout) (layout: int64) (depth: bool) : bool =
    if vertex.NoInputs then descriptorLayout layout
    elif depth then vertex.ColorIsFloat
    else true

// ---------------------------------------------------------------------------
// Pipeline construction. Callers hold busy.
// ---------------------------------------------------------------------------

let failure (fallback: int64) : int64 =
    if lost then errorDeviceLost else fallback

let storePipeline
    (slot: int)
    (program: EnvGraphics.Program)
    (vertex: VertexLayout)
    (area: Extent)
    (states: DynamicStates)
    (depth: bool)
    (output: int64)
    : int64 =
    let id: int64 = fresh ()
    let state: Pipeline =
        { Program = program
          Stride = vertex.VertexStride
          Position = vertex.PositionOffset
          Color = vertex.ColorOffset
          Width = area.ExtentWidth
          Height = area.ExtentHeight
          Depth = depth
          FloatColor = vertex.ColorIsFloat
          Procedural = vertex.NoInputs
          DynamicViewport = states.ViewportDynamic
          DynamicScissor = states.ScissorDynamic
          Live = true }
    let entry: PipelineSlot =
        { PipelineId = id
          State = state }
    pipelines.[slot] <- Some entry
    own ()
    wp output 0 id
    0L

/// Link with exactly the resources and vertex inputs the pipeline provides, so
/// shaders that need anything else are refused.
let linkProgram (vertexCode: byte[]) (fragmentCode: byte[]) (vertex: VertexLayout) : EnvGraphics.Program option =
    if vertex.NoInputs then
        EnvGraphics.spirvResources vertexCode fragmentCode proceduralUniformWords 0 1 0
    elif vertex.ColorIsFloat then
        EnvGraphics.spirvResources vertexCode fragmentCode 0 0 (-1) 2
    else
        EnvGraphics.spirvProgram vertexCode fragmentCode

/// Owned SPIR-V holding the single validated entry point of a stage, or None if
/// the module is dead or has no supported entry point of that name and stage.
let selectStage (entry: int64) (stage: int) : byte[] option =
    match getShader (p entry 24) with
    | None -> None
    | Some shader -> VulkanShader.select shader stage (p entry 32)

let buildPipeline
    (slot: int)
    (info: int64)
    (vertex: VertexLayout)
    (area: Extent)
    (states: DynamicStates)
    (depth: bool)
    (output: int64)
    : int64 =
    let vertexStage: int64 = findStage info stageVertex
    let fragmentStage: int64 = findStage info stageFragment
    if vertexStage = 0L || fragmentStage = 0L then
        errorFeature
    else
        match selectStage vertexStage stageVertex with
        | None -> failure errorFeature
        | Some vertexCode ->
            match selectStage fragmentStage stageFragment with
            | None -> failure errorFeature
            | Some fragmentCode ->
                match linkProgram vertexCode fragmentCode vertex with
                | None -> failure errorInitialization
                | Some program -> storePipeline slot program vertex area states depth output

/// Read the vertex, dynamic and viewport state, then build the pipeline.
let configurePipeline (slot: int) (info: int64) (depth: bool) (output: int64) : int64 =
    match readVertexLayout (p info 32) with
    | None -> errorFeature
    | Some vertex ->
        if not (vertexSupported vertex (p info 104) depth) then
            errorFeature
        else
            match readDynamicStates (p info 96) with
            | None -> errorFeature
            | Some states ->
                match readExtent (p info 56) states with
                | None -> errorFeature
                | Some area -> buildPipeline slot info vertex area states depth output

let createPipeline (info: int64) (output: int64) : int64 =
    let slot: int = freePipelineSlot ()
    if lost then
        errorDeviceLost
    elif not (validHeader info 28) then
        errorInitialization
    elif not (layoutExists (p info 104)) then
        errorInitialization
    else
        match VulkanPass.getPass (p info 112) with
        | None -> errorInitialization
        | Some pass ->
            if not (fixedStateSupported info pass.Depth) then
                errorFeature
            elif slot < 0 then
                errorHostMemory
            else
                configurePipeline slot info pass.Depth output

// ---------------------------------------------------------------------------
// Shader modules
// ---------------------------------------------------------------------------

let createShader (info: int64) (output: int64) : int64 =
    let code: int64 = p info 32
    let bytes: int64 = p info 24
    let slot: int = freeShaderSlot ()
    if r info 16 <> 0 || code = 0L || (code &&& 3L) <> 0L then
        errorInitialization
    elif bytes <= 0L || (bytes &&& 3L) <> 0L then
        errorInitialization
    elif slot < 0 then
        errorHostMemory
    else
        match VulkanShader.create code bytes with
        | None -> failure errorInitialization
        | Some shader ->
            let id: int64 = fresh ()
            let entry: ShaderSlot =
                { ShaderId = id
                  Shader = shader }
            shaders.[slot] <- Some entry
            own ()
            wp output 0 id
            0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateShaderModule")>]
let vkCreateShaderModule (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    if output = 0L then
        errorInitialization
    else
        wp output 0 0L
        if not (validDevice device) || not (validHeader info 16) then
            errorInitialization
        elif lost then
            errorDeviceLost
        elif allocator <> 0L then
            errorFeature
        elif busy then
            errorInitialization
        else
            busy <- true
            let result: int64 = createShader info output
            busy <- false
            result

/// Pipelines own their linked program, so a module may be destroyed before the
/// pipelines created from it.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyShaderModule")>]
let vkDestroyShaderModule (device: int64) (shaderModule: int64) (allocator: int64) : int64 =
    if shaderModule <> 0L && canDestroy device allocator then
        for index in 0 .. shaderLimit - 1 do
            match shaders.[index] with
            | Some slot ->
                if slot.ShaderId = shaderModule then
                    shaders.[index] <- None
                    drop ()
            | None -> ()
    0L

// ---------------------------------------------------------------------------
// Pipeline layouts
// ---------------------------------------------------------------------------

/// No push constants, and either no set or one live supported set layout.
let checkLayoutInfo (info: int64) : int64 =
    let count: int = r info 20
    let sets: int64 = p info 24
    if r info 16 <> 0 || r info 32 <> 0 then
        errorFeature
    elif count = 0 then
        0L
    elif count <> 1 then
        errorFeature
    elif sets = 0L then
        errorInitialization
    elif not (VulkanDescriptors.layoutValid (p sets 0)) then
        errorInitialization
    else
        0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreatePipelineLayout")>]
let vkCreatePipelineLayout (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    if output = 0L then
        errorInitialization
    else
        wp output 0 0L
        if not (validDevice device) || not (validHeader info 30) then
            errorInitialization
        elif lost then
            errorDeviceLost
        elif allocator <> 0L then
            errorFeature
        elif busy then
            errorInitialization
        else
            let status: int64 = checkLayoutInfo info
            let slot: int = layoutSlot 0L
            if status <> 0L then
                status
            elif slot < 0 then
                errorHostMemory
            else
                let id: int64 = fresh ()
                layouts.[slot] <- id
                layoutDescriptors.[slot] <- (r info 20 = 1)
                own ()
                wp output 0 id
                0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyPipelineLayout")>]
let vkDestroyPipelineLayout (device: int64) (layout: int64) (allocator: int64) : int64 =
    if layout <> 0L && canDestroy device allocator then
        let slot: int = layoutSlot layout
        if slot >= 0 then
            layouts.[slot] <- 0L
            layoutDescriptors.[slot] <- false
            drop ()
    0L

// ---------------------------------------------------------------------------
// Graphics pipelines
// ---------------------------------------------------------------------------

/// Each create info is attempted independently, as Vulkan requires. Failed
/// entries stay null and the first error is returned.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateGraphicsPipelines")>]
let vkCreateGraphicsPipelines
    (device: int64)
    (cache: int64)
    (createCount: int64)
    (infos: int64)
    (allocator: int64)
    (outputs: int64)
    : int64 =
    let count: int = int createCount
    if outputs = 0L || count <= 0 then
        errorInitialization
    else
        for index in 0 .. count - 1 do
            wp (outputs + int64 index * 8L) 0 0L
        if not (validDevice device) || infos = 0L || cache <> 0L then
            errorInitialization
        elif lost then
            errorDeviceLost
        elif allocator <> 0L then
            errorFeature
        elif busy then
            errorInitialization
        else
            busy <- true
            let mutable result: int64 = 0L
            for index in 0 .. count - 1 do
                let info: int64 = infos + int64 index * 144L
                let output: int64 = outputs + int64 index * 8L
                let status: int64 = createPipeline info output
                if result = 0L then
                    result <- status
            busy <- false
            result

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyPipeline")>]
let vkDestroyPipeline (device: int64) (pipeline: int64) (allocator: int64) : int64 =
    if pipeline <> 0L && canDestroy device allocator then
        let slot: int = pipelineSlot pipeline
        if slot >= 0 then
            match pipelines.[slot] with
            | Some entry ->
                // Invalidate records still held by callers before the program dies.
                entry.State.Live <- false
                pipelines.[slot] <- None
                releaseProgram entry.State.Program
                drop ()
            | None -> ()
    0L
