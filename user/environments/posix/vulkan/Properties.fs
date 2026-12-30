module VulkanProperties

// Physical-device queries for the RBT Render BGRA8 offscreen subset.
//
// Structure offsets are those of the Khronos Vulkan 1.0 headers under LP64:
// uint32_t, VkBool32, enums, flags and float are 4 bytes; VkDeviceSize, size_t
// and pointers are 8 bytes and 8-byte aligned.
//
// Every output structure is cleared before its supported fields are written, so
// a zero limit means "not supported" or "nothing guaranteed". Several limits are
// below the Vulkan 1.0 required minimums: this is a subset, not a conformant
// implementation.

open EnvironmentRuntime
open VulkanCore

// Clears a structure whose size is a multiple of four bytes.
let private clear (addr:int64) (bytes:int) : unit =
    let mutable offset : int = 0
    while offset < bytes do
        w addr offset 0
        offset <- offset + 4

// IEEE-754 binary32 bits of an integer in [0, 2^24), where conversion is exact.
let private floatBits (value:int) : int =
    if value <= 0 then 0
    else
        let mutable exponent : int = 0
        while (value >>> (exponent + 1)) <> 0 do
            exponent <- exponent + 1
        let fraction : int = (value <<< (23 - exponent)) &&& 0x007FFFFF
        ((exponent + 127) <<< 23) ||| fraction

// "RBT Render BGRA8 offscreen subset" as little-endian words. The cleared
// remainder of the 256-byte field supplies the terminator.
let private writeDeviceName (addr:int64) (offset:int) : unit =
    w addr offset 0x20544252          // "RBT "
    w addr (offset + 4) 0x646E6552    // "Rend"
    w addr (offset + 8) 0x42207265    // "er B"
    w addr (offset + 12) 0x38415247   // "GRA8"
    w addr (offset + 16) 0x66666F20   // " off"
    w addr (offset + 20) 0x65726373   // "scre"
    w addr (offset + 24) 0x73206E65   // "en s"
    w addr (offset + 28) 0x65736275   // "ubse"
    w addr (offset + 32) 0x00000074   // "t"

// VkPhysicalDeviceLimits, 504 bytes. The caller has cleared the structure;
// offsets not listed here stay zero.
let private writeLimits (addr:int64) : unit =
    let dim : int = maxDim ()

    // Images and memory
    w addr 4 dim                      // maxImageDimension2D
    w addr 16 1                       // maxImageArrayLayers
    w addr 24 4096                    // maxUniformBufferRange
    w addr 36 128                     // maxMemoryAllocationCount
    w addr 40 128                     // maxSamplerAllocationCount
    wp addr 48 64L                    // bufferImageGranularity (44 is padding)

    // Descriptors: one set holding at most one vertex-stage uniform buffer and one
    // fragment-stage combined image sampler, which counts as both a sampler and a
    // sampled image. Dynamic, storage and input-attachment limits stay zero.
    w addr 64 1                       // maxBoundDescriptorSets
    w addr 68 1                       // maxPerStageDescriptorSamplers
    w addr 72 1                       // maxPerStageDescriptorUniformBuffers
    w addr 80 1                       // maxPerStageDescriptorSampledImages
    w addr 92 2                       // maxPerStageResources: sampler + color attachment
    w addr 96 1                       // maxDescriptorSetSamplers
    w addr 100 1                      // maxDescriptorSetUniformBuffers
    w addr 116 1                      // maxDescriptorSetSampledImages

    // Vertex input and the vertex-to-fragment interface. Position and color may
    // both be vec4; gl_Position is a built-in outside the one user varying.
    w addr 128 2                      // maxVertexInputAttributes
    w addr 132 1                      // maxVertexInputBindings
    w addr 136 2047                   // maxVertexInputAttributeOffset
    w addr 140 2048                   // maxVertexInputBindingStride
    w addr 144 4                      // maxVertexOutputComponents: one vec4
    w addr 200 4                      // maxFragmentInputComponents: one vec4
    w addr 204 1                      // maxFragmentOutputAttachments
    w addr 212 1                      // maxFragmentCombinedOutputResources

    // Largest index of a 4-byte vertex in a buffer filling the arena. Capacity is
    // at most 2^31, so this fits a positive int.
    w addr 260 (int (capacity / 4L - 1L)) // maxDrawIndexedIndexValue

    // Viewport, confined to the largest render target
    w addr 276 1                      // maxViewports
    w addr 280 dim                    // maxViewportDimensions[0]
    w addr 284 dim                    // maxViewportDimensions[1]
    w addr 292 (floatBits dim)        // viewportBoundsRange[1]; [0] at 288 is 0.0

    // Alignments (300 is padding)
    wp addr 304 64L                   // minMemoryMapAlignment
    wp addr 312 64L                   // minTexelBufferOffsetAlignment
    wp addr 320 16L                   // minUniformBufferOffsetAlignment
    wp addr 328 64L                   // minStorageBufferOffsetAlignment

    // Framebuffer: one color attachment and optional depth, single-sampled, no stencil
    w addr 364 dim                    // maxFramebufferWidth
    w addr 368 dim                    // maxFramebufferHeight
    w addr 372 1                      // maxFramebufferLayers
    w addr 376 1                      // framebufferColorSampleCounts: 1_BIT
    w addr 380 1                      // framebufferDepthSampleCounts: 1_BIT
    w addr 392 1                      // maxColorAttachments
    w addr 396 1                      // sampledImageColorSampleCounts: 1_BIT

    // Queue and copies (476 is padding)
    w addr 440 1                      // discreteQueuePriorities
    wp addr 480 1L                    // optimalBufferCopyOffsetAlignment: no preference
    wp addr 488 1L                    // optimalBufferCopyRowPitchAlignment: no preference
    wp addr 496 64L                   // nonCoherentAtomSize

// VkPhysicalDeviceProperties, 824 bytes:
//     0 apiVersion          4 driverVersion      8 vendorID    12 deviceID
//    16 deviceType         20 deviceName[256]  276 pipelineCacheUUID[16]
//   292 padding           296 limits (504)     800 sparseProperties (20)
//   820 tail padding
// vendorID, deviceID and pipelineCacheUUID stay zero: there is no hardware
// identity to report and no pipeline cache to key.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetPhysicalDeviceProperties")>]
let vkGetPhysicalDeviceProperties (pd:int64) (properties:int64) : int64 =
    if physicalValid pd && properties <> 0L then
        clear properties 824
        w properties 0 0x00400000     // VK_API_VERSION_1_0
        w properties 4 1
        w properties 16 3             // VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU
        writeDeviceName properties 20
        writeLimits (properties + 296L)
    0L

// VkPhysicalDeviceFeatures: 55 VkBool32 values, 220 bytes, all VK_FALSE.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetPhysicalDeviceFeatures")>]
let vkGetPhysicalDeviceFeatures (pd:int64) (features:int64) : int64 =
    if physicalValid pd && features <> 0L then
        clear features 220
    0L

// VkQueueFamilyProperties, 24 bytes:
//     0 queueFlags    4 queueCount    8 timestampValidBits
//    12 minImageTransferGranularity (width, height, depth)
// Graphics queues must report a granularity of one texel in each dimension.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetPhysicalDeviceQueueFamilyProperties")>]
let vkGetPhysicalDeviceQueueFamilyProperties (pd:int64) (count:int64) (properties:int64) : int64 =
    if physicalValid pd && count <> 0L then
        if properties = 0L then
            w count 0 1
        elif r count 0 <> 0 then      // uint32_t: any nonzero capacity holds one
            clear properties 24
            w properties 0 5          // GRAPHICS_BIT (1) | TRANSFER_BIT (4)
            w properties 4 1
            w properties 12 1
            w properties 16 1
            w properties 20 1
            w count 0 1
    0L

// VkPhysicalDeviceMemoryProperties, 520 bytes:
//     0 memoryTypeCount     4 memoryTypes[32], 8 bytes each: propertyFlags, heapIndex
//   260 memoryHeapCount   264 memoryHeaps[16], 16 bytes each: size (u64), flags, padding
// Both types allocate from heap 0, whose index is left cleared. vkAllocateMemory
// bounds the sum of both types by this one heap size.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetPhysicalDeviceMemoryProperties")>]
let vkGetPhysicalDeviceMemoryProperties (pd:int64) (properties:int64) : int64 =
    if physicalValid pd && properties <> 0L then
        clear properties 520
        w properties 0 2
        w properties 4 6              // type 0: HOST_VISIBLE (2) | HOST_COHERENT (4)
        w properties 12 1             // type 1: DEVICE_LOCAL (1)
        w properties 260 1
        wp properties 264 capacity
        w properties 272 1            // heap 0: DEVICE_LOCAL (1)
    0L

// VkFormatProperties, 12 bytes:
//     0 linearTilingFeatures    4 optimalTilingFeatures    8 bufferFeatures
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetPhysicalDeviceFormatProperties")>]
let vkGetPhysicalDeviceFormatProperties (pd:int64) (format:int64) (properties:int64) : int64 =
    if physicalValid pd && properties <> 0L then
        let fmt : int = int format
        clear properties 12
        if fmt = 44 then              // B8G8R8A8_UNORM
            // COLOR_ATTACHMENT (0x80) | TRANSFER_SRC (0x4000) | TRANSFER_DST (0x8000)
            w properties 4 0xC080
        elif fmt = 37 then            // R8G8B8A8_UNORM
            // SAMPLED_IMAGE (0x1) | SAMPLED_IMAGE_FILTER_LINEAR (0x1000) | TRANSFER_DST (0x8000)
            w properties 4 0x9001
            w properties 8 0x40       // VERTEX_BUFFER
        elif fmt = 109 then           // R32G32B32A32_SFLOAT
            w properties 8 0x40       // VERTEX_BUFFER
        elif fmt = 126 then           // D32_SFLOAT
            w properties 4 0x200      // DEPTH_STENCIL_ATTACHMENT
    0L

// Usage accepted for each image format, by both this query and vkCreateImage:
//   B8G8R8A8_UNORM (44)   nonempty subset of TRANSFER_SRC (1) | TRANSFER_DST (2)
//                         | COLOR_ATTACHMENT (16)
//   R8G8B8A8_UNORM (37)   exactly TRANSFER_DST (2) | SAMPLED (4)
//   D32_SFLOAT (126)      exactly DEPTH_STENCIL_ATTACHMENT (32)
let supportsUsage (format:int) (usage:int) : bool =
    if format = 44 then usage <> 0 && (usage &&& 19) = usage
    elif format = 37 then usage = 6
    elif format = 126 then usage = 32
    else false

// Every supported image is 2D with optimal tiling and no create flags.
let private imageSupported (format:int) (imageType:int) (tiling:int) (usage:int) (flags:int) : bool =
    imageType = 1
    && tiling = 0
    && flags = 0
    && supportsUsage format usage

// VkImageFormatProperties, 32 bytes:
//     0 maxExtent (width, height, depth)   12 maxMipLevels   16 maxArrayLayers
//    20 sampleCounts                       24 maxResourceSize (u64)
// An unsupported combination returns VK_ERROR_FORMAT_NOT_SUPPORTED with the
// structure cleared, as the specification requires.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetPhysicalDeviceImageFormatProperties")>]
let vkGetPhysicalDeviceImageFormatProperties (pd:int64) (format:int64) (imageType:int64) (tiling:int64) (usage:int64) (flags:int64) (properties:int64) : int64 =
    if not (physicalValid pd) || properties = 0L then -3L
    else
        clear properties 32
        if not (imageSupported (int format) (int imageType) (int tiling) (int usage) (int flags)) then -11L
        else
            let dim : int = maxDim ()
            // Every supported image format is four bytes per texel.
            let largest : int64 = int64 dim * int64 dim * 4L
            w properties 0 dim
            w properties 4 dim
            w properties 8 1
            w properties 12 1
            w properties 16 1
            w properties 20 1         // VK_SAMPLE_COUNT_1_BIT
            wp properties 24 (if largest < capacity then largest else capacity)
            0L
