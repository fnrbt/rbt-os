"""Vulkan 1.0 consumer shared by the native and RBT differential processes.

The compared frames use only the unmodified `vulkan` binding, and both processes
issue the same calls for them. `rbt` changes the provider identity that is
required, adds the shader entry point selection check before the draws, and adds
negative controls of RBT's private window present symbol, called via ctypes.

Submission 1 clears an image by transfer and reads it back. Submission 2 draws
two triangles in a render pass and reads that back. Submission 3 draws a near
and then an overlapping far triangle with depth testing; its frame is written to
OUT/native-depth.bgra or OUT/rbt-depth.bgra. Every byte of each readback buffer
is compared with an expectation computed here, including the padding.

CFFI copies structs into arrays without retaining what they point to, so every
struct that holds pointers is bound to a local until the call using it returns.
"""

import ctypes
import os
import struct
from pathlib import Path

import vulkan as v
from vulkan._vulkan import ffi, lib

WIDTH, HEIGHT = 64, 48
FORMAT = v.VK_FORMAT_B8G8R8A8_UNORM

# Readback layout: nonzero offset, padded rows and a trailing guard.
COPY_OFFSET = 68
ROW_TEXELS = 77
ROW_BYTES = ROW_TEXELS * 4
READBACK_BYTES = COPY_OFFSET + ROW_BYTES * HEIGHT + 64
SENTINEL = 0xA5

FENCE_TIMEOUT_NS = 2_000_000_000

# Colors are RGBA bytes with distinct channels, so a swizzle cannot pass.
TRANSFER_CLEAR = (32, 144, 80, 176)
PASS_CLEAR = (12, 28, 52, 255)
FACE_A = (240, 48, 16, 255)
FACE_B = (24, 96, 224, 200)
DECOY = (255, 0, 255, 255)

# Corners in framebuffer pixels, y down. All map exactly to NDC floats, and no
# edge crosses a pixel center, so coverage does not depend on a tie-break rule.
TRIANGLE_A = ((4, 3), (36, 9), (10, 30))
TRIANGLE_B = ((60, 18), (54, 45), (26, 39))

VERTEX_STRIDE = 20
FIRST_VERTEX = 2
FIRST_INDEX = 4
VERTEX_OFFSET = -3

# Decoys surround the real data: ignoring firstVertex, firstIndex or
# vertexOffset stays within the buffers but paints visibly wrong pixels.
VERTICES = (
    ((0, 0), DECOY), ((64, 0), DECOY),
    (TRIANGLE_A[0], FACE_A), (TRIANGLE_A[1], FACE_A), (TRIANGLE_A[2], FACE_A),
    ((0, 48), DECOY), ((64, 48), DECOY),
    (TRIANGLE_B[0], FACE_B), (TRIANGLE_B[1], FACE_B), (TRIANGLE_B[2], FACE_B),
    ((0, 0), DECOY), ((64, 0), DECOY), ((0, 48), DECOY),
)
# After FIRST_INDEX these select vertices 7, 9, 8: opposite winding to A.
INDICES = (3, 4, 8, 5, 10, 12, 11)

# Depth submission: float4 position and float4 color. The near triangle is drawn
# first, so only a working depth test and depth write keep it on top.
DEPTH_FORMAT = v.VK_FORMAT_D32_SFLOAT
DEPTH_STRIDE = 32
DEPTH_PASS_CLEAR = (8, 64, 40, 144)
NEAR = (232, 180, 20, 220)
FAR = (36, 72, 200, 96)
TRIANGLE_NEAR = ((20, 12), (44, 18), (28, 39))
TRIANGLE_FAR = ((10, 21), (61, 27), (24, 45))
DEPTH_VERTICES = (
    ((0, 0), 0.0, DECOY),
    *((corner, 0.25, NEAR) for corner in TRIANGLE_NEAR),
    *((corner, 0.75, FAR) for corner in TRIANGLE_FAR),
    ((64, 48), 0.0, DECOY),
)
# Both draws share the last three indices and differ only in vertexOffset. The
# leading decoy indices stay within the vertex buffer under either offset.
DEPTH_INDICES = (2, 3, 6, 3, 4, 5)
DEPTH_FIRST_INDEX = 3
NEAR_VERTEX_OFFSET = -2
FAR_VERTEX_OFFSET = 1


def check(condition, message):
    """Like assert, but not removed by python -O."""
    if not condition:
        raise AssertionError(message)


class Scope:
    """Runs registered teardown calls in reverse order, even after a failure."""

    def __init__(self):
        self.calls = []

    def __enter__(self):
        return self

    def push(self, function, *args):
        self.calls.append((function, args))

    def __exit__(self, kind, error, trace):
        first = None
        while self.calls:
            function, args = self.calls.pop()
            try:
                function(*args)
            except Exception as problem:
                first = first or problem
        if first is not None and error is None:
            raise first
        return False


def handle(result, type_name):
    """Return one non-null handle of the exact type, unwrapping an array."""
    expected = ffi.typeof(type_name)
    if not isinstance(result, ffi.CData) or ffi.typeof(result) != expected:
        result = result[0]
    check(ffi.typeof(result) == expected, f"{type_name}: got {result!r}")
    check(result != ffi.NULL, f"{type_name}: null handle")
    return result


# ---- Provider and device selection ----

def check_provider(out, rbt):
    """Prove from the process map which Vulkan libraries are really loaded."""
    loaded = set()
    for line in Path("/proc/self/maps").read_text().splitlines():
        fields = line.split(maxsplit=5)
        if len(fields) == 6 and os.path.basename(fields[5]).startswith("libvulkan"):
            loaded.add(os.path.realpath(fields[5]))
    ours = os.path.realpath(out / "libvulkan.so.1")
    if rbt:
        check(loaded == {ours}, f"expected only {ours}, loaded {sorted(loaded)}")
    else:
        check(loaded, "no system Vulkan library is mapped")
        check(ours not in loaded, "native process loaded the RBT library")


def device_name(properties):
    name = properties.deviceName
    return name if isinstance(name, str) else ffi.string(name).decode("utf-8")


def select_device(instance, rbt):
    """Return (physical device, graphics family index) for the required GPU."""
    devices = v.vkEnumeratePhysicalDevices(instance)
    seen = []
    for candidate in devices:
        properties = v.vkGetPhysicalDeviceProperties(candidate)
        name = device_name(properties)
        seen.append(name)
        is_rbt = name.startswith("RBT Render")
        if is_rbt != rbt or (not rbt and properties.vendorID != 0x8086):
            continue
        check_device(candidate, properties, rbt)
        families = v.vkGetPhysicalDeviceQueueFamilyProperties(candidate)
        for index, family in enumerate(families):
            if family.queueCount and family.queueFlags & v.VK_QUEUE_GRAPHICS_BIT:
                return handle(candidate, "VkPhysicalDevice"), index
    raise AssertionError(f"no suitable {'RBT' if rbt else 'Intel'} device in {seen}")


def check_device(physical, properties, rbt):
    check((properties.apiVersion >> 22) & 0x7F >= 1, "apiVersion below 1.0")
    if rbt:
        check(properties.deviceType == v.VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU,
              "RBT device is not reported as virtual")
    else:
        check(properties.deviceType != v.VK_PHYSICAL_DEVICE_TYPE_CPU,
              "native reference is a software device")

    limits = properties.limits
    for name, needed in (
        ("maxImageDimension2D", max(WIDTH, HEIGHT)),
        ("maxFramebufferWidth", WIDTH),
        ("maxFramebufferHeight", HEIGHT),
        ("maxFramebufferLayers", 1),
        ("maxColorAttachments", 1),
        ("maxViewports", 1),
        ("maxVertexInputAttributes", 2),
        ("maxVertexInputBindings", 1),
        ("maxVertexInputAttributeOffset", 16),
        ("maxVertexInputBindingStride", VERTEX_STRIDE),
        ("maxMemoryAllocationCount", 4),
    ):
        actual = getattr(limits, name)
        check(actual >= needed, f"{name} is {actual}, need {needed}")
    check(limits.maxViewportDimensions[0] >= WIDTH
          and limits.maxViewportDimensions[1] >= HEIGHT, "viewport limit too small")

    color = v.vkGetPhysicalDeviceFormatProperties(physical, FORMAT)
    check(color.optimalTilingFeatures & v.VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT,
          "BGRA8 is not a color attachment format")
    for vertex_format in (v.VK_FORMAT_R32G32B32A32_SFLOAT, v.VK_FORMAT_R8G8B8A8_UNORM):
        support = v.vkGetPhysicalDeviceFormatProperties(physical, vertex_format)
        check(support.bufferFeatures & v.VK_FORMAT_FEATURE_VERTEX_BUFFER_BIT,
              f"format {vertex_format} is not a vertex format")


def check_depth_device(physical):
    limits = v.vkGetPhysicalDeviceProperties(physical).limits
    check(limits.maxVertexInputBindingStride >= DEPTH_STRIDE, "depth vertex stride too large")
    # Four allocations of the first submissions stay live beside three new ones.
    check(limits.maxMemoryAllocationCount >= 7, "too few memory allocations")
    depth = v.vkGetPhysicalDeviceFormatProperties(physical, DEPTH_FORMAT)
    check(depth.optimalTilingFeatures & v.VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT,
          "D32_SFLOAT is not a depth attachment format")


# ---- Memory-backed resources ----

def allocate(device, memory_properties, requirements, flags):
    check(requirements.size > 0, "empty memory requirement")
    for index in range(memory_properties.memoryTypeCount):
        available = memory_properties.memoryTypes[index].propertyFlags
        if requirements.memoryTypeBits & (1 << index) and available & flags == flags:
            info = v.VkMemoryAllocateInfo(
                sType=v.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                allocationSize=requirements.size,
                memoryTypeIndex=index)
            return handle(v.vkAllocateMemory(device, info, None), "VkDeviceMemory")
    raise AssertionError(f"no memory type for flags {flags:#x}")


def create_buffer(scope, device, memory_properties, size, usage):
    """Create a bound host-visible, host-coherent buffer."""
    info = v.VkBufferCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
        size=size,
        usage=usage,
        sharingMode=v.VK_SHARING_MODE_EXCLUSIVE)
    position = len(scope.calls)
    buffer = handle(v.vkCreateBuffer(device, info, None), "VkBuffer")
    scope.push(v.vkDestroyBuffer, device, buffer, None)
    requirements = v.vkGetBufferMemoryRequirements(device, buffer)
    check(requirements.size >= size, "buffer requirement below its size")
    memory = allocate(
        device, memory_properties, requirements,
        v.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | v.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)
    # Inserted below the buffer, so the buffer is destroyed before its memory.
    scope.calls.insert(position, (v.vkFreeMemory, (device, memory, None)))
    v.vkBindBufferMemory(device, buffer, memory, 0)
    return buffer, memory


def create_image(scope, device, memory_properties, image_format=FORMAT,
                 usage=(v.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT
                        | v.VK_IMAGE_USAGE_TRANSFER_SRC_BIT
                        | v.VK_IMAGE_USAGE_TRANSFER_DST_BIT)):
    info = v.VkImageCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
        imageType=v.VK_IMAGE_TYPE_2D,
        format=image_format,
        extent=v.VkExtent3D(width=WIDTH, height=HEIGHT, depth=1),
        mipLevels=1,
        arrayLayers=1,
        samples=v.VK_SAMPLE_COUNT_1_BIT,
        tiling=v.VK_IMAGE_TILING_OPTIMAL,
        usage=usage,
        sharingMode=v.VK_SHARING_MODE_EXCLUSIVE,
        initialLayout=v.VK_IMAGE_LAYOUT_UNDEFINED)
    position = len(scope.calls)
    image = handle(v.vkCreateImage(device, info, None), "VkImage")
    scope.push(v.vkDestroyImage, device, image, None)
    requirements = v.vkGetImageMemoryRequirements(device, image)
    memory = allocate(device, memory_properties, requirements, 0)
    scope.calls.insert(position, (v.vkFreeMemory, (device, memory, None)))
    v.vkBindImageMemory(device, image, memory, 0)
    return image


def map_memory(device, memory, size):
    mapped = v.vkMapMemory(device, memory, 0, size, 0)
    if isinstance(mapped, ffi.CData):
        mapped = ffi.buffer(ffi.cast("char *", mapped), size)
    return mapped


def write_memory(device, memory, data):
    mapped = map_memory(device, memory, len(data))
    try:
        mapped[0:len(data)] = data
    finally:
        v.vkUnmapMemory(device, memory)


def read_memory(device, memory, size):
    mapped = map_memory(device, memory, size)
    try:
        return bytes(mapped[0:size])
    finally:
        v.vkUnmapMemory(device, memory)


# ---- Pipeline ----

def create_render_pass(scope, device, depth=False):
    """One color attachment, plus a cleared and discarded depth one if asked."""
    color = v.VkAttachmentDescription(
        format=FORMAT,
        samples=v.VK_SAMPLE_COUNT_1_BIT,
        loadOp=v.VK_ATTACHMENT_LOAD_OP_CLEAR,
        storeOp=v.VK_ATTACHMENT_STORE_OP_STORE,
        stencilLoadOp=v.VK_ATTACHMENT_LOAD_OP_DONT_CARE,
        stencilStoreOp=v.VK_ATTACHMENT_STORE_OP_DONT_CARE,
        initialLayout=v.VK_IMAGE_LAYOUT_UNDEFINED,
        finalLayout=v.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL)
    reference = v.VkAttachmentReference(
        attachment=0, layout=v.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL)
    attachments, depth_reference = [color], None
    if depth:
        attachments.append(v.VkAttachmentDescription(
            format=DEPTH_FORMAT,
            samples=v.VK_SAMPLE_COUNT_1_BIT,
            loadOp=v.VK_ATTACHMENT_LOAD_OP_CLEAR,
            storeOp=v.VK_ATTACHMENT_STORE_OP_DONT_CARE,
            stencilLoadOp=v.VK_ATTACHMENT_LOAD_OP_DONT_CARE,
            stencilStoreOp=v.VK_ATTACHMENT_STORE_OP_DONT_CARE,
            initialLayout=v.VK_IMAGE_LAYOUT_UNDEFINED,
            finalLayout=v.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL))
        depth_reference = v.VkAttachmentReference(
            attachment=1, layout=v.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL)
    subpass = v.VkSubpassDescription(
        pipelineBindPoint=v.VK_PIPELINE_BIND_POINT_GRAPHICS,
        colorAttachmentCount=1,
        pColorAttachments=[reference],
        pDepthStencilAttachment=depth_reference)
    info = v.VkRenderPassCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
        attachmentCount=len(attachments),
        pAttachments=attachments,
        subpassCount=1,
        pSubpasses=[subpass])
    render_pass = handle(v.vkCreateRenderPass(device, info, None), "VkRenderPass")
    scope.push(v.vkDestroyRenderPass, device, render_pass, None)
    return render_pass


def create_view(scope, device, image, image_format=FORMAT,
                aspect=v.VK_IMAGE_ASPECT_COLOR_BIT):
    view_info = v.VkImageViewCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
        image=image,
        viewType=v.VK_IMAGE_VIEW_TYPE_2D,
        format=image_format,
        components=v.VkComponentMapping(
            r=v.VK_COMPONENT_SWIZZLE_IDENTITY, g=v.VK_COMPONENT_SWIZZLE_IDENTITY,
            b=v.VK_COMPONENT_SWIZZLE_IDENTITY, a=v.VK_COMPONENT_SWIZZLE_IDENTITY),
        subresourceRange=whole_range(aspect))
    view = handle(v.vkCreateImageView(device, view_info, None), "VkImageView")
    scope.push(v.vkDestroyImageView, device, view, None)
    return view


def create_framebuffer(scope, device, image, render_pass, depth_image=None):
    views = [create_view(scope, device, image)]
    if depth_image is not None:
        views.append(create_view(
            scope, device, depth_image, DEPTH_FORMAT, v.VK_IMAGE_ASPECT_DEPTH_BIT))
    info = v.VkFramebufferCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
        renderPass=render_pass,
        attachmentCount=len(views),
        pAttachments=views,
        width=WIDTH,
        height=HEIGHT,
        layers=1)
    framebuffer = handle(v.vkCreateFramebuffer(device, info, None), "VkFramebuffer")
    scope.push(v.vkDestroyFramebuffer, device, framebuffer, None)
    return framebuffer


def read_shader(path):
    code = path.read_bytes()
    check(len(code) >= 20 and len(code) % 4 == 0, f"{path}: bad SPIR-V size")
    check(struct.unpack_from("<I", code)[0] == 0x07230203, f"{path}: bad SPIR-V magic")
    return code


def create_shader(scope, device, code):
    info = v.VkShaderModuleCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
        codeSize=len(code),
        pCode=code)
    module = handle(v.vkCreateShaderModule(device, info, None), "VkShaderModule")
    scope.push(v.vkDestroyShaderModule, device, module, None)
    return module


def pipeline_factory(scope, device, render_pass, stride=VERTEX_STRIDE,
                     color_format=v.VK_FORMAT_R8G8B8A8_UNORM, depth_state=None):
    """Return create(vs_module, vs_name, fs_module, fs_name) -> VkPipeline.

    Every pipeline shares one layout, owned by scope, and the same fixed state.
    The caller owns each returned pipeline; binding errors propagate unchanged.
    """
    layout_info = v.VkPipelineLayoutCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO)
    layout = handle(v.vkCreatePipelineLayout(device, layout_info, None), "VkPipelineLayout")
    scope.push(v.vkDestroyPipelineLayout, device, layout, None)

    binding = v.VkVertexInputBindingDescription(
        binding=0, stride=stride, inputRate=v.VK_VERTEX_INPUT_RATE_VERTEX)
    position = v.VkVertexInputAttributeDescription(
        location=0, binding=0, format=v.VK_FORMAT_R32G32B32A32_SFLOAT, offset=0)
    color = v.VkVertexInputAttributeDescription(
        location=1, binding=0, format=color_format, offset=16)
    vertex_input = v.VkPipelineVertexInputStateCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,
        vertexBindingDescriptionCount=1,
        pVertexBindingDescriptions=[binding],
        vertexAttributeDescriptionCount=2,
        pVertexAttributeDescriptions=[position, color])
    assembly = v.VkPipelineInputAssemblyStateCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
        topology=v.VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST,
        primitiveRestartEnable=v.VK_FALSE)
    viewport = v.VkViewport(
        x=0.0, y=0.0, width=float(WIDTH), height=float(HEIGHT),
        minDepth=0.0, maxDepth=1.0)
    scissor = full_rect()
    viewport_state = v.VkPipelineViewportStateCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
        viewportCount=1,
        pViewports=[viewport],
        scissorCount=1,
        pScissors=[scissor])
    raster = v.VkPipelineRasterizationStateCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
        polygonMode=v.VK_POLYGON_MODE_FILL,
        cullMode=v.VK_CULL_MODE_NONE,
        frontFace=v.VK_FRONT_FACE_COUNTER_CLOCKWISE,
        lineWidth=1.0)
    multisample = v.VkPipelineMultisampleStateCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
        rasterizationSamples=v.VK_SAMPLE_COUNT_1_BIT)
    blend_attachment = v.VkPipelineColorBlendAttachmentState(
        blendEnable=v.VK_FALSE,
        colorWriteMask=(v.VK_COLOR_COMPONENT_R_BIT | v.VK_COLOR_COMPONENT_G_BIT
                        | v.VK_COLOR_COMPONENT_B_BIT | v.VK_COLOR_COMPONENT_A_BIT))
    blend = v.VkPipelineColorBlendStateCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,
        logicOpEnable=v.VK_FALSE,
        attachmentCount=1,
        pAttachments=[blend_attachment])

    def create(vs_module, vs_name, fs_module, fs_name):
        vertex_stage = v.VkPipelineShaderStageCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
            stage=v.VK_SHADER_STAGE_VERTEX_BIT,
            module=vs_module,
            pName=vs_name)
        fragment_stage = v.VkPipelineShaderStageCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
            stage=v.VK_SHADER_STAGE_FRAGMENT_BIT,
            module=fs_module,
            pName=fs_name)
        info = v.VkGraphicsPipelineCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
            stageCount=2,
            pStages=[vertex_stage, fragment_stage],
            pVertexInputState=vertex_input,
            pInputAssemblyState=assembly,
            pViewportState=viewport_state,
            pRasterizationState=raster,
            pMultisampleState=multisample,
            pDepthStencilState=depth_state,
            pColorBlendState=blend,
            layout=layout,
            renderPass=render_pass,
            subpass=0)
        return handle(
            v.vkCreateGraphicsPipelines(device, None, 1, [info], None), "VkPipeline")

    return create


def create_main_pipeline(scope, device, vs_code, fs_code, create_pipeline):
    # Shader modules live only until the pipeline exists.
    with Scope() as shaders:
        pipeline = create_pipeline(
            create_shader(shaders, device, vs_code), "main",
            create_shader(shaders, device, fs_code), "main")
        scope.push(v.vkDestroyPipeline, device, pipeline, None)
    return pipeline


# ---- Command recording ----

def whole_range(aspect):
    return v.VkImageSubresourceRange(
        aspectMask=aspect,
        baseMipLevel=0, levelCount=1, baseArrayLayer=0, layerCount=1)


def color_range():
    return whole_range(v.VK_IMAGE_ASPECT_COLOR_BIT)


def full_rect():
    return v.VkRect2D(
        offset=v.VkOffset2D(x=0, y=0),
        extent=v.VkExtent2D(width=WIDTH, height=HEIGHT))


def clear_color(rgba):
    return v.VkClearColorValue(float32=[channel / 255.0 for channel in rgba])


def begin(command):
    info = v.VkCommandBufferBeginInfo(
        sType=v.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO)
    v.vkBeginCommandBuffer(command, info)


def image_barrier(command, image, old, new, src_stage, src_access, dst_stage, dst_access):
    ignored = v.VK_QUEUE_FAMILY_IGNORED & 0xFFFFFFFF
    barrier = v.VkImageMemoryBarrier(
        sType=v.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
        srcAccessMask=src_access,
        dstAccessMask=dst_access,
        oldLayout=old,
        newLayout=new,
        srcQueueFamilyIndex=ignored,
        dstQueueFamilyIndex=ignored,
        image=image,
        subresourceRange=color_range())
    v.vkCmdPipelineBarrier(command, src_stage, dst_stage, 0, 0, None, 0, None, 1, [barrier])


def record_readback(command, image, buffer):
    """Copy the image, already in TRANSFER_SRC_OPTIMAL, for the host to read."""
    region = v.VkBufferImageCopy(
        bufferOffset=COPY_OFFSET,
        bufferRowLength=ROW_TEXELS,
        bufferImageHeight=0,
        imageSubresource=v.VkImageSubresourceLayers(
            aspectMask=v.VK_IMAGE_ASPECT_COLOR_BIT,
            mipLevel=0, baseArrayLayer=0, layerCount=1),
        imageOffset=v.VkOffset3D(x=0, y=0, z=0),
        imageExtent=v.VkExtent3D(width=WIDTH, height=HEIGHT, depth=1))
    v.vkCmdCopyImageToBuffer(
        command, image, v.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, [region])
    barrier = v.VkMemoryBarrier(
        sType=v.VK_STRUCTURE_TYPE_MEMORY_BARRIER,
        srcAccessMask=v.VK_ACCESS_TRANSFER_WRITE_BIT,
        dstAccessMask=v.VK_ACCESS_HOST_READ_BIT)
    v.vkCmdPipelineBarrier(
        command, v.VK_PIPELINE_STAGE_TRANSFER_BIT, v.VK_PIPELINE_STAGE_HOST_BIT,
        0, 1, [barrier], 0, None, 0, None)


def record_transfer_clear(command, image, readback):
    begin(command)
    image_barrier(
        command, image,
        v.VK_IMAGE_LAYOUT_UNDEFINED, v.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
        v.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, 0,
        v.VK_PIPELINE_STAGE_TRANSFER_BIT, v.VK_ACCESS_TRANSFER_WRITE_BIT)
    v.vkCmdClearColorImage(
        command, image, v.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
        clear_color(TRANSFER_CLEAR), 1, [color_range()])
    image_barrier(
        command, image,
        v.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, v.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
        v.VK_PIPELINE_STAGE_TRANSFER_BIT, v.VK_ACCESS_TRANSFER_WRITE_BIT,
        v.VK_PIPELINE_STAGE_TRANSFER_BIT, v.VK_ACCESS_TRANSFER_READ_BIT)
    record_readback(command, image, readback)
    v.vkEndCommandBuffer(command)


def draw_faces(command):
    v.vkCmdDraw(command, 3, 1, FIRST_VERTEX, 0)
    v.vkCmdDrawIndexed(command, 3, 1, FIRST_INDEX, VERTEX_OFFSET, 0)


def draw_near_then_far(command):
    for vertex_offset in (NEAR_VERTEX_OFFSET, FAR_VERTEX_OFFSET):
        v.vkCmdDrawIndexed(command, 3, 1, DEPTH_FIRST_INDEX, vertex_offset, 0)


def record_draws(command, image, readback, render_pass, framebuffer, pipeline,
                 vertex_buffer, index_buffer, clears, draw):
    """Record one render pass whose draws come from draw(command), then a readback."""
    begin(command)
    info = v.VkRenderPassBeginInfo(
        sType=v.VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
        renderPass=render_pass,
        framebuffer=framebuffer,
        renderArea=full_rect(),
        clearValueCount=len(clears),
        pClearValues=clears)
    v.vkCmdBeginRenderPass(command, info, v.VK_SUBPASS_CONTENTS_INLINE)
    v.vkCmdBindPipeline(command, v.VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline)
    v.vkCmdBindVertexBuffers(command, 0, 1, [vertex_buffer], [0])
    v.vkCmdBindIndexBuffer(command, index_buffer, 0, v.VK_INDEX_TYPE_UINT16)
    draw(command)
    v.vkCmdEndRenderPass(command)
    image_barrier(
        command, image,
        v.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, v.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
        v.VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
        v.VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
        v.VK_PIPELINE_STAGE_TRANSFER_BIT, v.VK_ACCESS_TRANSFER_READ_BIT)
    record_readback(command, image, readback)
    v.vkEndCommandBuffer(command)


def submit_and_wait(device, queue, command, fence):
    # The raw entry points return VK_NOT_READY and VK_TIMEOUT, which the
    # wrappers would raise.
    check(lib.vkGetFenceStatus(device, fence) == v.VK_NOT_READY,
          "fence is signaled before submission")
    fences = ffi.new("VkFence[]", [fence])
    result = lib.vkWaitForFences(device, 1, fences, v.VK_TRUE, 0)
    check(result == v.VK_TIMEOUT,
          f"zero-timeout wait on an unsignaled fence returned {result}")
    info = v.VkSubmitInfo(
        sType=v.VK_STRUCTURE_TYPE_SUBMIT_INFO,
        commandBufferCount=1,
        pCommandBuffers=[command])
    v.vkQueueSubmit(queue, 1, [info], fence)
    # Before the idle wait, so the fence wait itself must observe completion.
    result = lib.vkWaitForFences(device, 1, fences, v.VK_TRUE, FENCE_TIMEOUT_NS)
    check(result == v.VK_SUCCESS, f"fence wait after submission returned {result}")
    v.vkQueueWaitIdle(queue)
    check(lib.vkGetFenceStatus(device, fence) == v.VK_SUCCESS,
          "fence is not signaled after the queue became idle")


# ---- Expected results ----

def bgra(rgba):
    red, green, blue, alpha = rgba
    return bytes((blue, green, red, alpha))


def covers(triangle, x, y):
    """Exact pixel-center coverage, in half-pixel integer coordinates."""
    signs = set()
    for (x0, y0), (x1, y1) in zip(triangle, triangle[1:] + triangle[:1]):
        edge = (x1 - x0) * (2 * y + 1 - 2 * y0) - (y1 - y0) * (2 * x + 1 - 2 * x0)
        check(edge != 0, f"ambiguous coverage at ({x}, {y})")
        signs.add(edge > 0)
    return len(signs) == 1


def expected_draws(front, front_color, back, back_color, clear):
    """Packed frame of two triangles; front wins wherever they overlap."""
    frame = bytearray()
    for y in range(HEIGHT):
        for x in range(WIDTH):
            if covers(front, x, y):
                frame += bgra(front_color)
            elif covers(back, x, y):
                frame += bgra(back_color)
            else:
                frame += bgra(clear)
    return bytes(frame)


def verify_readback(raw, expected, label):
    """Check every pixel and every padding byte; return the packed frame."""
    check(len(raw) == READBACK_BYTES, f"{label}: short readback")
    frame = bytearray()
    padding = [raw[:COPY_OFFSET]]
    for y in range(HEIGHT):
        start = COPY_OFFSET + y * ROW_BYTES
        frame += raw[start:start + WIDTH * 4]
        padding.append(raw[start + WIDTH * 4:start + ROW_BYTES])
    padding.append(raw[COPY_OFFSET + HEIGHT * ROW_BYTES:])

    wrong = [i for i in range(0, len(expected), 4) if frame[i:i + 4] != expected[i:i + 4]]
    if wrong:
        i = wrong[0]
        raise AssertionError(
            f"{label}: {len(wrong)} wrong pixels, first at "
            f"({i // 4 % WIDTH}, {i // 4 // WIDTH}): "
            f"BGRA {tuple(frame[i:i + 4])}, expected {tuple(expected[i:i + 4])}")
    for index, block in enumerate(padding):
        check(block == bytes([SENTINEL]) * len(block),
              f"{label}: copy overwrote padding block {index}")
    return bytes(frame)


def verify_pixels(frame, landmarks):
    for x, y, color, meaning in landmarks:
        start = (y * WIDTH + x) * 4
        actual = frame[start:start + 4]
        check(actual == bgra(color),
              f"{meaning} at ({x}, {y}): BGRA {tuple(actual)}, expected {tuple(bgra(color))}")


def verify_landmarks(frame):
    """Hand-picked pixels, independent of the coverage function above."""
    verify_pixels(frame, (
        (0, 0, PASS_CLEAR, "top-left background"),
        (63, 0, PASS_CLEAR, "top-right background"),
        (0, 47, PASS_CLEAR, "bottom-left background"),
        (63, 47, PASS_CLEAR, "bottom-right background"),
        (16, 14, FACE_A, "vkCmdDraw face"),
        (46, 34, FACE_B, "vkCmdDrawIndexed face"),
        (16, 33, PASS_CLEAR, "first face flipped vertically"),
        (47, 14, PASS_CLEAR, "first face flipped horizontally"),
        (46, 13, PASS_CLEAR, "second face flipped vertically"),
        (17, 34, PASS_CLEAR, "second face flipped horizontally"),
    ))

    pixels = [frame[i:i + 4] for i in range(0, len(frame), 4)]
    check(set(pixels) == {bgra(PASS_CLEAR), bgra(FACE_A), bgra(FACE_B)},
          "frame does not consist of exactly three colors")
    # The exact areas are 414 and 396 pixels.
    for color in (FACE_A, FACE_B):
        check(350 < pixels.count(bgra(color)) < 450, "face has an implausible area")


def verify_depth_landmarks(frame):
    """Hand-picked pixels of the depth frame, also independent of covers()."""
    verify_pixels(frame, (
        (32, 24, NEAR, "center overlap, near must hide the later far draw"),
        (30, 27, NEAR, "overlap below the center"),
        (28, 16, NEAR, "near-only face"),
        (46, 30, FAR, "far-only face, right of near"),
        (18, 28, FAR, "far-only face, left of near"),
        (26, 41, FAR, "far-only face, below near"),
        (0, 0, DEPTH_PASS_CLEAR, "top-left background"),
        (63, 0, DEPTH_PASS_CLEAR, "top-right background"),
        (0, 47, DEPTH_PASS_CLEAR, "bottom-left background"),
        (63, 47, DEPTH_PASS_CLEAR, "bottom-right background"),
    ))


def vertex_bytes():
    data = bytearray()
    for (x, y), color in VERTICES:
        data += struct.pack(
            "<4f4B", x / (WIDTH / 2) - 1.0, y / (HEIGHT / 2) - 1.0, 0.0, 1.0, *color)
    check(len(data) == len(VERTICES) * VERTEX_STRIDE, "vertex layout mismatch")
    return bytes(data)


def depth_vertex_bytes():
    data = bytearray()
    for (x, y), z, color in DEPTH_VERTICES:
        data += struct.pack(
            "<8f", x / (WIDTH / 2) - 1.0, y / (HEIGHT / 2) - 1.0, z, 1.0,
            *(channel / 255.0 for channel in color))
    check(len(data) == len(DEPTH_VERTICES) * DEPTH_STRIDE, "depth vertex layout mismatch")
    return bytes(data)


# ---- Depth submission ----

def render_depth(scope, device, memory_properties, queue, command, fence,
                 image, readback, readback_memory, vs_code, fs_code):
    """Draw near then far with depth testing; return the verified packed frame.

    The command buffer must be reset and the fence unsignaled. The color image
    and readback buffer are reused; everything else is new and owned by scope.
    """
    depth_image = create_image(
        scope, device, memory_properties, DEPTH_FORMAT,
        v.VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT)
    vertices = depth_vertex_bytes()
    vertex_buffer, vertex_memory = create_buffer(
        scope, device, memory_properties, len(vertices),
        v.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT)
    write_memory(device, vertex_memory, vertices)
    indices = struct.pack(f"<{len(DEPTH_INDICES)}H", *DEPTH_INDICES)
    index_buffer, index_memory = create_buffer(
        scope, device, memory_properties, len(indices),
        v.VK_BUFFER_USAGE_INDEX_BUFFER_BIT)
    write_memory(device, index_memory, indices)

    render_pass = create_render_pass(scope, device, depth=True)
    framebuffer = create_framebuffer(scope, device, image, render_pass, depth_image)
    depth_state = v.VkPipelineDepthStencilStateCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
        depthTestEnable=v.VK_TRUE,
        depthWriteEnable=v.VK_TRUE,
        depthCompareOp=v.VK_COMPARE_OP_LESS,
        depthBoundsTestEnable=v.VK_FALSE,
        stencilTestEnable=v.VK_FALSE,
        minDepthBounds=0.0,
        maxDepthBounds=1.0)
    create_pipeline = pipeline_factory(
        scope, device, render_pass, DEPTH_STRIDE,
        v.VK_FORMAT_R32G32B32A32_SFLOAT, depth_state)
    pipeline = create_main_pipeline(scope, device, vs_code, fs_code, create_pipeline)

    clears = [
        v.VkClearValue(color=clear_color(DEPTH_PASS_CLEAR)),
        v.VkClearValue(depthStencil=v.VkClearDepthStencilValue(depth=1.0, stencil=0))]
    write_memory(device, readback_memory, bytes([SENTINEL]) * READBACK_BYTES)
    record_draws(command, image, readback, render_pass, framebuffer, pipeline,
                 vertex_buffer, index_buffer, clears, draw_near_then_far)
    submit_and_wait(device, queue, command, fence)
    frame = verify_readback(
        read_memory(device, readback_memory, READBACK_BYTES),
        expected_draws(TRIANGLE_NEAR, NEAR, TRIANGLE_FAR, FAR, DEPTH_PASS_CLEAR),
        "depth triangles")
    verify_depth_landmarks(frame)
    return frame


# ---- Private window present, RBT only ----

def reject_present(out, render_calls, device, image, what):
    """Require the real private symbol to refuse, without entering the renderer."""
    # The library is already loaded, so this opens the same instance of it.
    present = ctypes.CDLL(str(out / "libvulkan.so.1")).rbt_window_present_vk_image
    present.argtypes = [ctypes.c_void_p, ctypes.c_uint64]
    present.restype = ctypes.c_int
    before = render_calls()
    result = present(int(ffi.cast("uintptr_t", device)), int(ffi.cast("uintptr_t", image)))
    check(result == -1, f"window present of {what} returned {result}, expected -1")
    check(render_calls() == before, f"window present of {what} reached the renderer")


def check_present_rejected(out, render_calls, instance, device, queue, image):
    """The image must be rendered, waited for and in TRANSFER_SRC_OPTIMAL.

    No window was granted to this process, so even the valid pair is refused.
    """
    def reject(other_device, other_image, what):
        reject_present(out, render_calls, other_device, other_image, what)

    reject(device, image, "a rendered image without a window grant")
    reject(ffi.NULL, image, "a rendered image on a null device")
    reject(instance, image, "a rendered image on an instance handle")
    reject(queue, image, "a rendered image on a queue handle")
    reject(device, ffi.NULL, "a null image")


def check_stale_present(out, render_calls, device, rendered):
    """Teardown step: the device is live, but its rendered image is destroyed."""
    for image in rendered:
        check(v.vkGetImageMemoryRequirements(device, image).size == 0,
              "rendered image outlived its destruction")
        reject_present(out, render_calls, device, image, "a destroyed image")


# ---- Entry point ----

def run(out: Path, rbt: bool, render_calls=lambda: 0) -> bytes:
    """Exercise the loaded Vulkan library; return the packed 64x48 BGRA frame.

    The depth frame is written to OUT/native-depth.bgra or OUT/rbt-depth.bgra.
    render_calls() counts entries into RBT's renderer; native runs ignore it.
    """
    out = Path(out)
    rendered = []
    with Scope() as scope:
        application = v.VkApplicationInfo(
            sType=v.VK_STRUCTURE_TYPE_APPLICATION_INFO,
            pApplicationName="vulkan-differential",
            applicationVersion=1,
            pEngineName="none",
            engineVersion=1,
            apiVersion=v.VK_MAKE_VERSION(1, 0, 0))
        instance_info = v.VkInstanceCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
            pApplicationInfo=application)
        instance = handle(v.vkCreateInstance(instance_info, None), "VkInstance")
        scope.push(v.vkDestroyInstance, instance, None)
        physical, family = select_device(instance, rbt)
        check_depth_device(physical)
        memory_properties = v.vkGetPhysicalDeviceMemoryProperties(physical)

        queue_info = v.VkDeviceQueueCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
            queueFamilyIndex=family,
            queueCount=1,
            pQueuePriorities=[1.0])
        device_info = v.VkDeviceCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
            queueCreateInfoCount=1,
            pQueueCreateInfos=[queue_info])
        device = handle(v.vkCreateDevice(physical, device_info, None), "VkDevice")
        scope.push(v.vkDestroyDevice, device, None)
        if rbt:
            # Runs after every child is destroyed and before the device is.
            scope.push(check_stale_present, out, render_calls, device, rendered)
        queue = handle(v.vkGetDeviceQueue(device, family, 0), "VkQueue")

        image = create_image(scope, device, memory_properties)
        readback, readback_memory = create_buffer(
            scope, device, memory_properties, READBACK_BYTES,
            v.VK_BUFFER_USAGE_TRANSFER_DST_BIT)
        vertices = vertex_bytes()
        vertex_buffer, vertex_memory = create_buffer(
            scope, device, memory_properties, len(vertices),
            v.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT)
        write_memory(device, vertex_memory, vertices)
        indices = struct.pack(f"<{len(INDICES)}H", *INDICES)
        index_buffer, index_memory = create_buffer(
            scope, device, memory_properties, len(indices),
            v.VK_BUFFER_USAGE_INDEX_BUFFER_BIT)
        write_memory(device, index_memory, indices)

        render_pass = create_render_pass(scope, device)
        framebuffer = create_framebuffer(scope, device, image, render_pass)
        vs_code = read_shader(out / "triangle.vert.spv")
        fs_code = read_shader(out / "triangle.frag.spv")
        create_pipeline = pipeline_factory(scope, device, render_pass)
        pipeline = create_main_pipeline(scope, device, vs_code, fs_code, create_pipeline)
        if rbt:
            # Before the draws, so they also prove the main pipeline is unharmed.
            from shader.selection import check as check_selection
            check_selection(v, device, vs_code, fs_code, create_pipeline)

        pool_info = v.VkCommandPoolCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
            flags=v.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
            queueFamilyIndex=family)
        pool = handle(v.vkCreateCommandPool(device, pool_info, None), "VkCommandPool")
        scope.push(v.vkDestroyCommandPool, device, pool, None)
        command_info = v.VkCommandBufferAllocateInfo(
            sType=v.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
            commandPool=pool,
            level=v.VK_COMMAND_BUFFER_LEVEL_PRIMARY,
            commandBufferCount=1)
        command = handle(v.vkAllocateCommandBuffers(device, command_info), "VkCommandBuffer")
        scope.push(v.vkFreeCommandBuffers, device, pool, 1, [command])
        fence_info = v.VkFenceCreateInfo(sType=v.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO)
        fence = handle(v.vkCreateFence(device, fence_info, None), "VkFence")
        scope.push(v.vkDestroyFence, device, fence, None)

        blank = bytes([SENTINEL]) * READBACK_BYTES

        # Submission 1: transfer clear.
        write_memory(device, readback_memory, blank)
        record_transfer_clear(command, image, readback)
        submit_and_wait(device, queue, command, fence)
        verify_readback(
            read_memory(device, readback_memory, READBACK_BYTES),
            bgra(TRANSFER_CLEAR) * (WIDTH * HEIGHT), "transfer clear")

        v.vkResetFences(device, 1, [fence])
        v.vkResetCommandBuffer(command, 0)

        # Submission 2: render pass with both draw forms.
        write_memory(device, readback_memory, blank)
        record_draws(command, image, readback, render_pass, framebuffer, pipeline,
                     vertex_buffer, index_buffer,
                     [v.VkClearValue(color=clear_color(PASS_CLEAR))], draw_faces)
        submit_and_wait(device, queue, command, fence)
        frame = verify_readback(
            read_memory(device, readback_memory, READBACK_BYTES),
            expected_draws(TRIANGLE_A, FACE_A, TRIANGLE_B, FACE_B, PASS_CLEAR),
            "triangles")
        verify_landmarks(frame)
        if rbt:
            # Submission 3 then proves the refusals left the image and queue usable.
            check_present_rejected(out, render_calls, instance, device, queue, image)
            rendered.append(image)

        v.vkResetFences(device, 1, [fence])
        v.vkResetCommandBuffer(command, 0)

        # Submission 3: depth-tested overlap into the same color image.
        depth_frame = render_depth(
            scope, device, memory_properties, queue, command, fence,
            image, readback, readback_memory, vs_code, fs_code)

        # Checked while the instance is alive and any driver is still mapped.
        check_provider(out, rbt)

    if rbt:
        reject_present(out, render_calls, device, image, "a destroyed image and device")
    (out / f"{'rbt' if rbt else 'native'}-depth.bgra").write_bytes(depth_frame)
    return frame
