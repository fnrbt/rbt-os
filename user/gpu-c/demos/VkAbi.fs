/// Vulkan 1.0 LP64 ABI for the F# demos: state offsets, native memory helpers, SDK imports.
module VkAbi

/// Names the rbtc intrinsic or native symbol that replaces a definition's body.
type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

// ---- Render target ----

#if CUBE
[<Literal>]
let Width = 512
[<Literal>]
let Height = 384
[<Literal>]
let ColorBytes = 786432L
#else
[<Literal>]
let Width = 320
[<Literal>]
let Height = 240
[<Literal>]
let ColorBytes = 307200L
#endif

// ---- Byte offsets into the shared state block; every slot is one qword ----

[<Literal>]
let Instance = 0L
[<Literal>]
let Physical = 8L
[<Literal>]
let Device = 16L
[<Literal>]
let Queue = 24L
[<Literal>]
let Family = 32L
[<Literal>]
let Color = 40L
[<Literal>]
let ColorMem = 48L
[<Literal>]
let ColorView = 56L
[<Literal>]
let Depth = 64L
[<Literal>]
let DepthMem = 72L
[<Literal>]
let DepthView = 80L
[<Literal>]
let Readback = 88L
[<Literal>]
let ReadbackMem = 96L
[<Literal>]
let ReadbackPtr = 104L
[<Literal>]
let Input = 112L
[<Literal>]
let InputMem = 120L
[<Literal>]
let InputPtr = 128L
[<Literal>]
let Auxiliary = 136L
[<Literal>]
let AuxiliaryMem = 144L
[<Literal>]
let Texture = 152L
[<Literal>]
let TextureMem = 160L
[<Literal>]
let TextureView = 168L
[<Literal>]
let Sampler = 176L
[<Literal>]
let SetLayout = 184L
[<Literal>]
let DescriptorPool = 192L
[<Literal>]
let DescriptorSet = 200L
[<Literal>]
let Vert = 208L
[<Literal>]
let Frag = 216L
[<Literal>]
let Pass = 224L
[<Literal>]
let Framebuffer = 232L
[<Literal>]
let Layout = 240L
[<Literal>]
let Pipeline = 248L
[<Literal>]
let Pool = 256L
[<Literal>]
let Command = 264L
[<Literal>]
let Fence = 272L

// ---- Native memory. Intrinsic bodies only satisfy the type checker; rbtc replaces them. ----

[<CompilerIntrinsic("ptr_read64")>]
let rd (addr: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let rd32 (addr: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let wr (addr: int64) (value: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let w32 (addr: int64) (value: int) : unit = failwith "intrinsic"

/// Clear size bytes; size must be a multiple of 8.
let zero (addr: int64) (size: int64) : unit =
    let mutable i = 0L
    while i < size do
        wr (addr + i) 0L
        i <- i + 8L

/// Copy non-overlapping memory; bytes must be a multiple of 4.
let copy (dst: int64) (src: int64) (bytes: int64) : unit =
    let mutable i = 0L
    while i < bytes do
        w32 (dst + i) (rd32 (src + i))
        i <- i + 4L

/// Clear a Vulkan struct (size a multiple of 8), set sType at +0, and return its address.
/// This leaves pNext (+8) null.
let info (addr: int64) (size: int64) (sType: int) : int64 =
    zero addr size
    w32 addr sType
    addr

// ---- Vulkan imports ----
// Every parameter is passed as int64; the callee reads the low 32 bits of uint32/int32/enum
// arguments. VkResult is 32-bit in eax, so callers test (int ret), never the full int64.

// Instance and device
[<CompilerIntrinsic("sysv-dynamic:vkCreateInstance")>]
let vkCreateInstance (createInfo: int64) (allocator: int64) (instanceOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyInstance")>]
let vkDestroyInstance (instance: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkEnumeratePhysicalDevices")>]
let vkEnumeratePhysicalDevices (instance: int64) (countInOut: int64) (devicesOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkGetPhysicalDeviceQueueFamilyProperties")>]
let vkGetPhysicalDeviceQueueFamilyProperties (physical: int64) (countInOut: int64) (propertiesOut: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkGetPhysicalDeviceMemoryProperties")>]
let vkGetPhysicalDeviceMemoryProperties (physical: int64) (propertiesOut: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCreateDevice")>]
let vkCreateDevice (physical: int64) (createInfo: int64) (allocator: int64) (deviceOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyDevice")>]
let vkDestroyDevice (device: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDeviceWaitIdle")>]
let vkDeviceWaitIdle (device: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkGetDeviceQueue")>]
let vkGetDeviceQueue (device: int64) (family: int64) (index: int64) (queueOut: int64) : unit = failwith "intrinsic"

// Memory
[<CompilerIntrinsic("sysv-dynamic:vkAllocateMemory")>]
let vkAllocateMemory (device: int64) (allocateInfo: int64) (allocator: int64) (memoryOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkFreeMemory")>]
let vkFreeMemory (device: int64) (memory: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkMapMemory")>]
let vkMapMemory (device: int64) (memory: int64) (offset: int64) (size: int64) (flags: int64) (dataOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkUnmapMemory")>]
let vkUnmapMemory (device: int64) (memory: int64) : unit = failwith "intrinsic"

// Buffers
[<CompilerIntrinsic("sysv-dynamic:vkCreateBuffer")>]
let vkCreateBuffer (device: int64) (createInfo: int64) (allocator: int64) (bufferOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyBuffer")>]
let vkDestroyBuffer (device: int64) (buffer: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkGetBufferMemoryRequirements")>]
let vkGetBufferMemoryRequirements (device: int64) (buffer: int64) (requirementsOut: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkBindBufferMemory")>]
let vkBindBufferMemory (device: int64) (buffer: int64) (memory: int64) (offset: int64) : int64 = failwith "intrinsic"

// Images
[<CompilerIntrinsic("sysv-dynamic:vkCreateImage")>]
let vkCreateImage (device: int64) (createInfo: int64) (allocator: int64) (imageOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyImage")>]
let vkDestroyImage (device: int64) (image: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkGetImageMemoryRequirements")>]
let vkGetImageMemoryRequirements (device: int64) (image: int64) (requirementsOut: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkBindImageMemory")>]
let vkBindImageMemory (device: int64) (image: int64) (memory: int64) (offset: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCreateImageView")>]
let vkCreateImageView (device: int64) (createInfo: int64) (allocator: int64) (viewOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyImageView")>]
let vkDestroyImageView (device: int64) (view: int64) (allocator: int64) : unit = failwith "intrinsic"

// Shaders, render pass and pipeline
[<CompilerIntrinsic("sysv-dynamic:vkCreateShaderModule")>]
let vkCreateShaderModule (device: int64) (createInfo: int64) (allocator: int64) (moduleOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyShaderModule")>]
let vkDestroyShaderModule (device: int64) (shader: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCreateRenderPass")>]
let vkCreateRenderPass (device: int64) (createInfo: int64) (allocator: int64) (renderPassOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyRenderPass")>]
let vkDestroyRenderPass (device: int64) (renderPass: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCreateFramebuffer")>]
let vkCreateFramebuffer (device: int64) (createInfo: int64) (allocator: int64) (framebufferOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyFramebuffer")>]
let vkDestroyFramebuffer (device: int64) (framebuffer: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCreatePipelineLayout")>]
let vkCreatePipelineLayout (device: int64) (createInfo: int64) (allocator: int64) (layoutOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyPipelineLayout")>]
let vkDestroyPipelineLayout (device: int64) (layout: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCreateGraphicsPipelines")>]
let vkCreateGraphicsPipelines (device: int64) (cache: int64) (count: int64) (createInfos: int64) (allocator: int64) (pipelinesOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyPipeline")>]
let vkDestroyPipeline (device: int64) (pipeline: int64) (allocator: int64) : unit = failwith "intrinsic"

// Command pool and buffers
[<CompilerIntrinsic("sysv-dynamic:vkCreateCommandPool")>]
let vkCreateCommandPool (device: int64) (createInfo: int64) (allocator: int64) (poolOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyCommandPool")>]
let vkDestroyCommandPool (device: int64) (pool: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkAllocateCommandBuffers")>]
let vkAllocateCommandBuffers (device: int64) (allocateInfo: int64) (commandsOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkBeginCommandBuffer")>]
let vkBeginCommandBuffer (command: int64) (beginInfo: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkEndCommandBuffer")>]
let vkEndCommandBuffer (command: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkResetCommandBuffer")>]
let vkResetCommandBuffer (command: int64) (flags: int64) : int64 = failwith "intrinsic"

// Command recording
[<CompilerIntrinsic("sysv-dynamic:vkCmdBeginRenderPass")>]
let vkCmdBeginRenderPass (command: int64) (beginInfo: int64) (contents: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdEndRenderPass")>]
let vkCmdEndRenderPass (command: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdBindPipeline")>]
let vkCmdBindPipeline (command: int64) (bindPoint: int64) (pipeline: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdCopyImageToBuffer")>]
let vkCmdCopyImageToBuffer (command: int64) (image: int64) (imageLayout: int64) (buffer: int64) (regionCount: int64) (regions: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdPipelineBarrier")>]
let vkCmdPipelineBarrier (command: int64) (srcStages: int64) (dstStages: int64) (dependencyFlags: int64) (memoryCount: int64) (memoryBarriers: int64) (bufferCount: int64) (bufferBarriers: int64) (imageCount: int64) (imageBarriers: int64) : unit = failwith "intrinsic"

// Submission and synchronization; the vkWaitForFences timeout is in nanoseconds
[<CompilerIntrinsic("sysv-dynamic:vkCreateFence")>]
let vkCreateFence (device: int64) (createInfo: int64) (allocator: int64) (fenceOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyFence")>]
let vkDestroyFence (device: int64) (fence: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkResetFences")>]
let vkResetFences (device: int64) (count: int64) (fences: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkWaitForFences")>]
let vkWaitForFences (device: int64) (count: int64) (fences: int64) (waitAll: int64) (timeout: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkQueueSubmit")>]
let vkQueueSubmit (queue: int64) (count: int64) (submits: int64) (fence: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkQueueWaitIdle")>]
let vkQueueWaitIdle (queue: int64) : int64 = failwith "intrinsic"

#if CUBE
// Cube: sampled texture, descriptors and non-indexed draw
[<CompilerIntrinsic("sysv-dynamic:vkCreateSampler")>]
let vkCreateSampler (device: int64) (createInfo: int64) (allocator: int64) (samplerOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroySampler")>]
let vkDestroySampler (device: int64) (sampler: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCreateDescriptorSetLayout")>]
let vkCreateDescriptorSetLayout (device: int64) (createInfo: int64) (allocator: int64) (setLayoutOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyDescriptorSetLayout")>]
let vkDestroyDescriptorSetLayout (device: int64) (setLayout: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCreateDescriptorPool")>]
let vkCreateDescriptorPool (device: int64) (createInfo: int64) (allocator: int64) (poolOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkDestroyDescriptorPool")>]
let vkDestroyDescriptorPool (device: int64) (pool: int64) (allocator: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkAllocateDescriptorSets")>]
let vkAllocateDescriptorSets (device: int64) (allocateInfo: int64) (setsOut: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkUpdateDescriptorSets")>]
let vkUpdateDescriptorSets (device: int64) (writeCount: int64) (writes: int64) (copyCount: int64) (copies: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdBindDescriptorSets")>]
let vkCmdBindDescriptorSets (command: int64) (bindPoint: int64) (layout: int64) (firstSet: int64) (setCount: int64) (sets: int64) (dynamicCount: int64) (dynamicOffsets: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdCopyBufferToImage")>]
let vkCmdCopyBufferToImage (command: int64) (buffer: int64) (image: int64) (imageLayout: int64) (regionCount: int64) (regions: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdDraw")>]
let vkCmdDraw (command: int64) (vertexCount: int64) (instanceCount: int64) (firstVertex: int64) (firstInstance: int64) : unit = failwith "intrinsic"
#else
// Triangle: vertex/index input and indexed draw (vertexOffset is signed)
[<CompilerIntrinsic("sysv-dynamic:vkCmdBindVertexBuffers")>]
let vkCmdBindVertexBuffers (command: int64) (firstBinding: int64) (count: int64) (buffers: int64) (offsets: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdBindIndexBuffer")>]
let vkCmdBindIndexBuffer (command: int64) (buffer: int64) (offset: int64) (indexType: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("sysv-dynamic:vkCmdDrawIndexed")>]
let vkCmdDrawIndexed (command: int64) (indexCount: int64) (instanceCount: int64) (firstIndex: int64) (vertexOffset: int64) (firstInstance: int64) : unit = failwith "intrinsic"
#endif
