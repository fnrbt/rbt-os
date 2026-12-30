module VkPipeline

open VkAbi

// Shaders, render pass, framebuffer and graphics pipeline, plus the cube's
// sampler and descriptors. Struct offsets are the LP64 Vulkan 1.0 layouts.
// Setup leaves earlier handles in place on failure; release cleans them up.

// Temporary create-output slot: a handle is published only on VK_SUCCESS.
[<Literal>]
let OutHandle = 512L

[<Literal>]
let FloatOne = 0x3F800000

let publish (s: int64) (slot: int64) (result: int64) (failure: int64) : int64 =
    // VkResult is 32-bit; the upper half of the return register is undefined.
    if int result = 0 then
        wr (s + slot) (rd (s + OutHandle))
        0L
    else
        failure

// IEEE-754 single bits of an integer in 1 .. 2^24-1.
let floatBits (value: int) : int =
    let mutable mantissa = value
    let mutable exponent = 150
    while mantissa < 0x800000 do
        mantissa <- mantissa <<< 1
        exponent <- exponent - 1
    (exponent <<< 23) ||| (mantissa &&& 0x7FFFFF)

#if CUBE
let createSampler (s: int64) : int64 =
    let ci = info (s + 1024L) 80L 31
    w32 (ci + 20L) 1 // magFilter LINEAR
    w32 (ci + 24L) 1 // minFilter LINEAR
    w32 (ci + 32L) 2 // addressModeU/V/W CLAMP_TO_EDGE
    w32 (ci + 36L) 2
    w32 (ci + 40L) 2
    // mipLodBias, minLod and maxLod stay 0: only mip 0 exists.
    publish s Sampler (vkCreateSampler (rd (s + Device)) ci 0L (s + OutHandle)) 50L

let createSetLayout (s: int64) : int64 =
    let bindings = s + 1088L
    zero bindings 48L
    // Binding 0: UNIFORM_BUFFER, vertex stage.
    w32 (bindings + 4L) 6
    w32 (bindings + 8L) 1
    w32 (bindings + 12L) 1
    // Binding 1: COMBINED_IMAGE_SAMPLER, fragment stage.
    w32 (bindings + 24L) 1
    w32 (bindings + 28L) 1
    w32 (bindings + 32L) 1
    w32 (bindings + 36L) 16
    let ci = info (s + 1024L) 32L 32
    w32 (ci + 20L) 2
    wr (ci + 24L) bindings
    publish s SetLayout (vkCreateDescriptorSetLayout (rd (s + Device)) ci 0L (s + OutHandle)) 51L

let createDescriptorPool (s: int64) : int64 =
    let sizes = s + 1088L
    w32 sizes 6
    w32 (sizes + 4L) 1
    w32 (sizes + 8L) 1
    w32 (sizes + 12L) 1
    let ci = info (s + 1024L) 40L 33
    w32 (ci + 20L) 1 // maxSets
    w32 (ci + 24L) 2 // poolSizeCount
    wr (ci + 32L) sizes
    publish s DescriptorPool (vkCreateDescriptorPool (rd (s + Device)) ci 0L (s + OutHandle)) 52L

let allocateDescriptorSet (s: int64) : int64 =
    let ai = info (s + 1024L) 40L 34
    wr (ai + 16L) (rd (s + DescriptorPool))
    w32 (ai + 24L) 1
    wr (ai + 32L) (s + SetLayout)
    publish s DescriptorSet (vkAllocateDescriptorSets (rd (s + Device)) ai (s + OutHandle)) 53L

let writeDescriptorSet (s: int64) : unit =
    let buffer = s + 1152L
    wr buffer (rd (s + Input))
    wr (buffer + 8L) 0L
    wr (buffer + 16L) 1216L
    let image = s + 1184L
    zero image 24L
    wr image (rd (s + Sampler))
    wr (image + 8L) (rd (s + TextureView))
    w32 (image + 16L) 5 // SHADER_READ_ONLY_OPTIMAL
    // Two contiguous 64-byte VkWriteDescriptorSet entries.
    let uniform = info (s + 1024L) 64L 35
    wr (uniform + 16L) (rd (s + DescriptorSet))
    w32 (uniform + 32L) 1
    w32 (uniform + 36L) 6
    wr (uniform + 48L) buffer // pBufferInfo
    let sampled = info (s + 1088L) 64L 35
    wr (sampled + 16L) (rd (s + DescriptorSet))
    w32 (sampled + 24L) 1 // dstBinding
    w32 (sampled + 32L) 1
    w32 (sampled + 36L) 1
    wr (sampled + 40L) image // pImageInfo
    vkUpdateDescriptorSets (rd (s + Device)) 2L uniform 0L 0L

let setupDescriptors (s: int64) : int64 =
    let mutable status = createSampler s
    if status = 0L then
        status <- createSetLayout s
    if status = 0L then
        status <- createDescriptorPool s
    if status = 0L then
        status <- allocateDescriptorSet s
    if status = 0L then
        writeDescriptorSet s
    status
#endif

// entry addresses an {offset from assets, byte length} pair in the header.
let createShader (s: int64) (assets: int64) (entry: int64) (slot: int64) (failure: int64) : int64 =
    let ci = info (s + 1024L) 40L 16
    wr (ci + 24L) (rd (entry + 8L))
    wr (ci + 32L) (assets + rd entry)
    publish s slot (vkCreateShaderModule (rd (s + Device)) ci 0L (s + OutHandle)) failure

let createRenderPass (s: int64) : int64 =
    // Two 36-byte VkAttachmentDescription entries; initialLayout is UNDEFINED.
    let color = s + 1088L
    zero color 72L
    w32 (color + 4L) 44 // B8G8R8A8_UNORM
    w32 (color + 8L) 1
    w32 (color + 12L) 1 // LOAD_OP_CLEAR; storeOp 0 is STORE
    w32 (color + 20L) 2 // stencil load/store DONT_CARE
    w32 (color + 24L) 1
    w32 (color + 32L) 2 // COLOR_ATTACHMENT_OPTIMAL
    let depth = color + 36L
    w32 (depth + 4L) 126 // D32_SFLOAT
    w32 (depth + 8L) 1
    w32 (depth + 12L) 1 // LOAD_OP_CLEAR
    w32 (depth + 16L) 1 // STORE_OP_DONT_CARE
    w32 (depth + 20L) 2
    w32 (depth + 24L) 1
    w32 (depth + 32L) 3 // DEPTH_STENCIL_ATTACHMENT_OPTIMAL
    // VkAttachmentReference {attachment, layout}: color, then depth.
    let refs = s + 1168L
    w32 refs 0
    w32 (refs + 4L) 2
    w32 (refs + 8L) 1
    w32 (refs + 12L) 3
    let subpass = s + 1216L
    zero subpass 72L // pipelineBindPoint 0 is GRAPHICS
    w32 (subpass + 24L) 1
    wr (subpass + 32L) refs
    wr (subpass + 48L) (refs + 8L)
    let ci = info (s + 1024L) 64L 38
    w32 (ci + 20L) 2
    wr (ci + 24L) color
    w32 (ci + 32L) 1
    wr (ci + 40L) subpass
    publish s Pass (vkCreateRenderPass (rd (s + Device)) ci 0L (s + OutHandle)) 56L

let createFramebuffer (s: int64) : int64 =
    let views = s + 1088L
    wr views (rd (s + ColorView))
    wr (views + 8L) (rd (s + DepthView))
    let ci = info (s + 1024L) 64L 37
    wr (ci + 24L) (rd (s + Pass))
    w32 (ci + 32L) 2
    wr (ci + 40L) views
    w32 (ci + 48L) Width
    w32 (ci + 52L) Height
    w32 (ci + 56L) 1
    publish s Framebuffer (vkCreateFramebuffer (rd (s + Device)) ci 0L (s + OutHandle)) 57L

let createPipelineLayout (s: int64) : int64 =
    let ci = info (s + 1024L) 48L 30
#if CUBE
    w32 (ci + 20L) 1
    wr (ci + 24L) (s + SetLayout)
#endif
    publish s Layout (vkCreatePipelineLayout (rd (s + Device)) ci 0L (s + OutHandle)) 58L

let createPipeline (s: int64) : int64 =
    let name = s + 1152L
    wr name 0x6E69616DL // "main" with NUL padding, little endian

    // Two contiguous 48-byte VkPipelineShaderStageCreateInfo entries.
    let stages = info (s + 1024L) 48L 18
    w32 (stages + 20L) 1 // VERTEX
    wr (stages + 24L) (rd (s + Vert))
    wr (stages + 32L) name
    let fragment = info (s + 1072L) 48L 18
    w32 (fragment + 20L) 16 // FRAGMENT
    wr (fragment + 24L) (rd (s + Frag))
    wr (fragment + 32L) name

    let vertexInput = info (s + 1280L) 48L 19
#if CUBE
    // The cube's vertex shader fetches from the UBO by gl_VertexIndex.
#else
    let binding = s + 1344L
    zero binding 16L // binding 0, inputRate VERTEX
    w32 (binding + 4L) 32
    // {location, binding, format R32G32B32A32_SFLOAT, offset}
    let attributes = s + 1360L
    zero attributes 32L
    w32 (attributes + 8L) 109
    w32 (attributes + 16L) 1
    w32 (attributes + 24L) 109
    w32 (attributes + 28L) 16
    w32 (vertexInput + 20L) 1
    wr (vertexInput + 24L) binding
    w32 (vertexInput + 32L) 2
    wr (vertexInput + 40L) attributes
#endif

    let assembly = info (s + 1408L) 32L 20
    w32 (assembly + 20L) 3 // TRIANGLE_LIST

    let viewport = s + 1472L
    zero viewport 24L // x, y and minDepth are 0
    w32 (viewport + 8L) (floatBits Width)
    w32 (viewport + 12L) (floatBits Height)
    w32 (viewport + 20L) FloatOne
    let scissor = s + 1504L
    zero scissor 16L
    w32 (scissor + 8L) Width
    w32 (scissor + 12L) Height
    let viewportState = info (s + 1536L) 48L 22
    w32 (viewportState + 20L) 1
    wr (viewportState + 24L) viewport
    w32 (viewportState + 32L) 1
    wr (viewportState + 40L) scissor

    // Zero selects polygonMode FILL and cullMode NONE.
    let raster = info (s + 1600L) 64L 23
    w32 (raster + 56L) FloatOne // lineWidth

    let multisample = info (s + 1664L) 48L 24
    w32 (multisample + 20L) 1

    let depthStencil = info (s + 1728L) 104L 25
    w32 (depthStencil + 20L) 1 // depthTestEnable
    w32 (depthStencil + 24L) 1 // depthWriteEnable
    w32 (depthStencil + 28L) 1 // LESS

    let blendAttachment = s + 1856L
    zero blendAttachment 32L
    w32 (blendAttachment + 28L) 15 // RGBA write mask
    let blend = info (s + 1920L) 56L 26
    w32 (blend + 28L) 1
    wr (blend + 32L) blendAttachment

    let ci = info (s + 2048L) 144L 28
    w32 (ci + 20L) 2
    wr (ci + 24L) stages
    wr (ci + 32L) vertexInput
    wr (ci + 40L) assembly
    // +48 pTessellationState and +96 pDynamicState stay null.
    wr (ci + 56L) viewportState
    wr (ci + 64L) raster
    wr (ci + 72L) multisample
    wr (ci + 80L) depthStencil
    wr (ci + 88L) blend
    wr (ci + 104L) (rd (s + Layout))
    wr (ci + 112L) (rd (s + Pass))
    w32 (ci + 136L) (-1) // no base pipeline index
    publish s Pipeline (vkCreateGraphicsPipelines (rd (s + Device)) 0L 1L ci 0L (s + OutHandle)) 59L

let setup (s: int64) (assets: int64) : int64 =
    let mutable status = 0L
#if CUBE
    status <- setupDescriptors s
#endif
    if status = 0L then
        status <- createShader s assets assets Vert 54L
    if status = 0L then
        status <- createShader s assets (assets + 16L) Frag 55L
    if status = 0L then
        status <- createRenderPass s
    if status = 0L then
        status <- createFramebuffer s
    if status = 0L then
        status <- createPipelineLayout s
    if status = 0L then
        status <- createPipeline s
    status

// The caller must ensure the GPU has finished using these objects. Slots are
// cleared after destruction, so a repeated release is harmless.
let release (s: int64) : unit =
    let device = rd (s + Device)
    if device <> 0L then
        if rd (s + Pipeline) <> 0L then
            vkDestroyPipeline device (rd (s + Pipeline)) 0L
            wr (s + Pipeline) 0L
        if rd (s + Layout) <> 0L then
            vkDestroyPipelineLayout device (rd (s + Layout)) 0L
            wr (s + Layout) 0L
        if rd (s + Framebuffer) <> 0L then
            vkDestroyFramebuffer device (rd (s + Framebuffer)) 0L
            wr (s + Framebuffer) 0L
        if rd (s + Pass) <> 0L then
            vkDestroyRenderPass device (rd (s + Pass)) 0L
            wr (s + Pass) 0L
        if rd (s + Frag) <> 0L then
            vkDestroyShaderModule device (rd (s + Frag)) 0L
            wr (s + Frag) 0L
        if rd (s + Vert) <> 0L then
            vkDestroyShaderModule device (rd (s + Vert)) 0L
            wr (s + Vert) 0L
#if CUBE
        // Destroying the pool also frees its descriptor set.
        if rd (s + DescriptorPool) <> 0L then
            vkDestroyDescriptorPool device (rd (s + DescriptorPool)) 0L
            wr (s + DescriptorPool) 0L
            wr (s + DescriptorSet) 0L
        if rd (s + SetLayout) <> 0L then
            vkDestroyDescriptorSetLayout device (rd (s + SetLayout)) 0L
            wr (s + SetLayout) 0L
        if rd (s + Sampler) <> 0L then
            vkDestroySampler device (rd (s + Sampler)) 0L
            wr (s + Sampler) 0L
#endif
