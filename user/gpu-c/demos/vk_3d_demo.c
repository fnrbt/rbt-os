#include <vulkan/vulkan.h>
#include <stdint.h>
#include <stddef.h>
#include "rbt_pal.h"

/* Standard C11 Vulkan 1.1 3D demo running natively on rbt-os ring-3 VirGL3D.
 * Passes REAL binary SPIR-V vertex + fragment shaders (magic 0x07230203),
 * creates instance/device/renderpass/pipeline/buffers/images/framebuffer,
 * records a depth-tested indexed draw + vkCmdCopyImageToBuffer, submits via
 * vkQueueSubmit, verifies readback pixels, and presents via rbt_pal_gpu_present.
 */

static void vk_log(const char *s) {
    size_t n = 0;
    while (s[n]) n++;
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, s, n);
}

static void vk_log_px(const char *label, uint32_t r, uint32_t g, uint32_t b) {
    static const char hex[] = "0123456789ABCDEF";
    char buf[64];
    size_t p = 0;
    while (label[p] && p < 40) { buf[p] = label[p]; p++; }
    buf[p++] = '=';
    buf[p++] = '0'; buf[p++] = 'x';
    buf[p++] = hex[(r >> 4) & 15]; buf[p++] = hex[r & 15];
    buf[p++] = hex[(g >> 4) & 15]; buf[p++] = hex[g & 15];
    buf[p++] = hex[(b >> 4) & 15]; buf[p++] = hex[b & 15];
    buf[p++] = '\n';
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, buf, p);
}

static int vk_near_u8(uint32_t a, uint32_t e, uint32_t tol) {
    uint32_t d = (a > e) ? (a - e) : (e - a);
    return d <= tol;
}

/* Hand-assembled valid SPIR-V 1.0 binary modules (magic 0x07230203).
 *
 * Vertex shader (model = Vertex = 0):
 *   layout(location = 0) in vec4 aPos;       // %id=10
 *   layout(location = 1) in vec4 aCol;       // %id=11
 *   layout(builtin = Position) out vec4 pos; // %id=12
 *   layout(location = 0) out vec4 vCol;      // %id=13
 *   void main() { pos = aPos; vCol = aCol; }
 */
static const uint32_t g_vs_spv[] = {
    0x07230203U, 0x00010000U, 0x00000000U, 20U, 0U,
    /* OpEntryPoint Vertex %1 "main\0" %10 %11 %12 %13 */
    (9U << 16) | 15U, 0U, 1U, 0x6E69616DU, 0U, 10U, 11U, 12U, 13U,
    /* OpDecorate %10 Location 0 */
    (4U << 16) | 71U, 10U, 30U, 0U,
    /* OpDecorate %11 Location 1 */
    (4U << 16) | 71U, 11U, 30U, 1U,
    /* OpDecorate %12 BuiltIn Position(0) */
    (4U << 16) | 71U, 12U, 11U, 0U,
    /* OpDecorate %13 Location 0 */
    (4U << 16) | 71U, 13U, 30U, 0U,
    /* Types: %2=float, %3=vec4, %4=ptr(in,vec4), %5=ptr(out,vec4) */
    (3U << 16) | 22U, 2U, 32U,
    (4U << 16) | 23U, 3U, 2U, 4U,
    (4U << 16) | 32U, 4U, 1U, 3U,
    (4U << 16) | 32U, 5U, 3U, 3U,
    /* Variables */
    (4U << 16) | 59U, 4U, 10U, 1U,
    (4U << 16) | 59U, 4U, 11U, 1U,
    (4U << 16) | 59U, 5U, 12U, 3U,
    (4U << 16) | 59U, 5U, 13U, 3U,
    /* %14 = OpLoad %3 %10; OpStore %12 %14 */
    (4U << 16) | 61U, 3U, 14U, 10U,
    (3U << 16) | 62U, 12U, 14U,
    /* %15 = OpLoad %3 %11; OpStore %13 %15 */
    (4U << 16) | 61U, 3U, 15U, 11U,
    (3U << 16) | 62U, 13U, 15U,
    /* OpReturn */
    (1U << 16) | 253U,
};

/* Fragment shader (model = Fragment = 4):
 *   layout(location = 0) in vec4 vCol;   // %id=10
 *   layout(location = 0) out vec4 oCol;  // %id=11
 *   void main() { oCol = vCol; }
 */
static const uint32_t g_fs_spv[] = {
    0x07230203U, 0x00010000U, 0x00000000U, 16U, 0U,
    /* OpEntryPoint Fragment %1 "main\0" %10 %11 */
    (7U << 16) | 15U, 4U, 1U, 0x6E69616DU, 0U, 10U, 11U,
    /* OpDecorate %10 Location 0 */
    (4U << 16) | 71U, 10U, 30U, 0U,
    /* OpDecorate %11 Location 0 */
    (4U << 16) | 71U, 11U, 30U, 0U,
    /* Types */
    (3U << 16) | 22U, 2U, 32U,
    (4U << 16) | 23U, 3U, 2U, 4U,
    (4U << 16) | 32U, 4U, 1U, 3U,
    (4U << 16) | 32U, 5U, 3U, 3U,
    /* Variables */
    (4U << 16) | 59U, 4U, 10U, 1U,
    (4U << 16) | 59U, 5U, 11U, 3U,
    /* %12 = OpLoad %3 %10; OpStore %11 %12 */
    (4U << 16) | 61U, 3U, 12U, 10U,
    (3U << 16) | 62U, 11U, 12U,
    /* OpReturn */
    (1U << 16) | 253U,
};

typedef struct vk_vert {
    float x, y, z, w;
    float r, g, b, a;
} vk_vert_t;

static const vk_vert_t g_vk_verts[6] = {
    /* Near triangle (Z = 0.2, coral-red) */
    { -0.55f, -0.55f, 0.20f, 1.0f,  1.0f, 0.25f, 0.25f, 1.0f },
    {  0.55f, -0.55f, 0.20f, 1.0f,  1.0f, 0.25f, 0.25f, 1.0f },
    {  0.00f,  0.65f, 0.20f, 1.0f,  1.0f, 0.25f, 0.25f, 1.0f },
    /* Far triangle (Z = 0.8, emerald-teal) */
    { -0.85f,  0.75f, 0.80f, 1.0f,  0.0f, 0.90f, 0.65f, 1.0f },
    {  0.85f,  0.75f, 0.80f, 1.0f,  0.0f, 0.90f, 0.65f, 1.0f },
    {  0.00f, -0.85f, 0.80f, 1.0f,  0.0f, 0.90f, 0.65f, 1.0f },
};

static const uint16_t g_vk_indices[6] = { 0, 1, 2, 3, 4, 5 };

#define VK_W 320U
#define VK_H 240U

int vk_3d_demo_main(void) {
    vk_log("[VK-3D] start\n");

    VkInstance inst = NULL;
    VkInstanceCreateInfo ici = { .sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
    if (vkCreateInstance(&ici, NULL, &inst) != VK_SUCCESS) { vk_log("[VK-3D] FAIL inst\n"); return 1; }

    uint32_t pd_cnt = 1U;
    VkPhysicalDevice pd = NULL;
    if (vkEnumeratePhysicalDevices(inst, &pd_cnt, &pd) != VK_SUCCESS || pd_cnt < 1U) {
        vk_log("[VK-3D] FAIL physdev\n"); return 2;
    }

    float prio = 1.0f;
    VkDeviceQueueCreateInfo qci = { VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, NULL, 0, 0, 1, &prio };
    VkDeviceCreateInfo dci = { .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .queueCreateInfoCount = 1, .pQueueCreateInfos = &qci };
    VkDevice dev = NULL;
    if (vkCreateDevice(pd, &dci, NULL, &dev) != VK_SUCCESS) { vk_log("[VK-3D] FAIL device\n"); return 3; }

    VkQueue queue = NULL;
    vkGetDeviceQueue(dev, 0, 0, &queue);

    /* Create VBO, IBO, and readback buffer (size = color_bytes + 4096 for staging) */
    uint32_t color_bytes = VK_W * VK_H * 4U;
    VkBuffer vbo = 0, ibo = 0, rb = 0;
    VkBufferCreateInfo bci = { .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO };
    bci.size = sizeof(g_vk_verts); bci.usage = VK_BUFFER_USAGE_VERTEX_BUFFER_BIT;
    vkCreateBuffer(dev, &bci, NULL, &vbo);
    bci.size = sizeof(g_vk_indices); bci.usage = VK_BUFFER_USAGE_INDEX_BUFFER_BIT;
    vkCreateBuffer(dev, &bci, NULL, &ibo);
    bci.size = color_bytes + 4096U; bci.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    vkCreateBuffer(dev, &bci, NULL, &rb);

    VkMemoryRequirements mr;
    VkMemoryAllocateInfo mai = { .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
    VkDeviceMemory vmem = 0, imem = 0, rbmem = 0;
    vkGetBufferMemoryRequirements(dev, vbo, &mr); mai.allocationSize = mr.size;
    vkAllocateMemory(dev, &mai, NULL, &vmem); vkBindBufferMemory(dev, vbo, vmem, 0);
    vkGetBufferMemoryRequirements(dev, ibo, &mr); mai.allocationSize = mr.size;
    vkAllocateMemory(dev, &mai, NULL, &imem); vkBindBufferMemory(dev, ibo, imem, 0);
    vkGetBufferMemoryRequirements(dev, rb, &mr); mai.allocationSize = mr.size;
    vkAllocateMemory(dev, &mai, NULL, &rbmem); vkBindBufferMemory(dev, rb, rbmem, 0);

    void *ptr = NULL;
    vkMapMemory(dev, vmem, 0, sizeof(g_vk_verts), 0, &ptr);
    for (size_t i = 0; i < sizeof(g_vk_verts); i++) ((uint8_t *)ptr)[i] = ((const uint8_t *)g_vk_verts)[i];
    vkUnmapMemory(dev, vmem);

    vkMapMemory(dev, imem, 0, sizeof(g_vk_indices), 0, &ptr);
    for (size_t i = 0; i < sizeof(g_vk_indices); i++) ((uint8_t *)ptr)[i] = ((const uint8_t *)g_vk_indices)[i];
    vkUnmapMemory(dev, imem);

    /* Color + depth images & views */
    VkImageCreateInfo imci = { .sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO };
    imci.imageType = VK_IMAGE_TYPE_2D; imci.extent = (VkExtent3D){ VK_W, VK_H, 1 };
    imci.mipLevels = 1; imci.arrayLayers = 1; imci.samples = VK_SAMPLE_COUNT_1_BIT;
    imci.format = VK_FORMAT_B8G8R8A8_UNORM; imci.usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
    VkImage cimg = 0, dimg = 0;
    vkCreateImage(dev, &imci, NULL, &cimg);
    imci.format = VK_FORMAT_D32_SFLOAT; imci.usage = VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT;
    vkCreateImage(dev, &imci, NULL, &dimg);

    VkImageViewCreateInfo vci = { .sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO };
    vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vci.image = cimg; vci.format = VK_FORMAT_B8G8R8A8_UNORM;
    VkImageView cview = 0, dview = 0;
    vkCreateImageView(dev, &vci, NULL, &cview);
    vci.image = dimg; vci.format = VK_FORMAT_D32_SFLOAT;
    vkCreateImageView(dev, &vci, NULL, &dview);

    /* SPIR-V shader modules */
    VkShaderModuleCreateInfo smci = { .sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO };
    VkShaderModule vs = 0, fs = 0;
    smci.codeSize = sizeof(g_vs_spv); smci.pCode = g_vs_spv;
    if (vkCreateShaderModule(dev, &smci, NULL, &vs) != VK_SUCCESS) { vk_log("[VK-3D] FAIL VS spv\n"); return 4; }
    smci.codeSize = sizeof(g_fs_spv); smci.pCode = g_fs_spv;
    if (vkCreateShaderModule(dev, &smci, NULL, &fs) != VK_SUCCESS) { vk_log("[VK-3D] FAIL FS spv\n"); return 5; }

    /* RenderPass + Framebuffer */
    VkAttachmentDescription atts[2] = {
        { 0, VK_FORMAT_B8G8R8A8_UNORM, VK_SAMPLE_COUNT_1_BIT, VK_ATTACHMENT_LOAD_OP_CLEAR, VK_ATTACHMENT_STORE_OP_STORE, 0, 0, 0, 0 },
        { 0, VK_FORMAT_D32_SFLOAT, VK_SAMPLE_COUNT_1_BIT, VK_ATTACHMENT_LOAD_OP_CLEAR, VK_ATTACHMENT_STORE_OP_DONT_CARE, 0, 0, 0, 0 },
    };
    VkRenderPassCreateInfo rpci = { .sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO };
    rpci.attachmentCount = 2; rpci.pAttachments = atts;
    VkRenderPass rp = 0;
    vkCreateRenderPass(dev, &rpci, NULL, &rp);

    VkImageView fviews[2] = { cview, dview };
    VkFramebufferCreateInfo fbci = { .sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO };
    fbci.renderPass = rp; fbci.attachmentCount = 2; fbci.pAttachments = fviews;
    fbci.width = VK_W; fbci.height = VK_H; fbci.layers = 1;
    VkFramebuffer fb = 0;
    vkCreateFramebuffer(dev, &fbci, NULL, &fb);

    /* Graphics Pipeline */
    VkPipelineLayout pl = 0;
    VkPipelineLayoutCreateInfo plci = { .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO };
    vkCreatePipelineLayout(dev, &plci, NULL, &pl);

    VkPipelineShaderStageCreateInfo stages[2] = {
        { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_VERTEX_BIT, vs, "main", NULL },
        { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_FRAGMENT_BIT, fs, "main", NULL },
    };
    VkVertexInputBindingDescription vbind = { 0, (uint32_t)sizeof(vk_vert_t), VK_VERTEX_INPUT_RATE_VERTEX };
    VkVertexInputAttributeDescription vattrs[2] = {
        { 0, 0, VK_FORMAT_R32G32B32A32_SFLOAT, 0 },
        { 1, 0, VK_FORMAT_R32G32B32A32_SFLOAT, 16 },
    };
    VkPipelineVertexInputStateCreateInfo vi = { .sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO };
    vi.vertexBindingDescriptionCount = 1; vi.pVertexBindingDescriptions = &vbind;
    vi.vertexAttributeDescriptionCount = 2; vi.pVertexAttributeDescriptions = vattrs;
    VkPipelineInputAssemblyStateCreateInfo ia = { VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO, NULL, 0, VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST, VK_FALSE };
    VkPipelineRasterizationStateCreateInfo rs = { .sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO };
    rs.cullMode = VK_CULL_MODE_NONE; rs.lineWidth = 1.0f;
    VkPipelineDepthStencilStateCreateInfo ds = { .sType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO };
    ds.depthTestEnable = VK_TRUE; ds.depthWriteEnable = VK_TRUE; ds.depthCompareOp = VK_COMPARE_OP_LESS;

    VkGraphicsPipelineCreateInfo gpci = { .sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO };
    gpci.stageCount = 2; gpci.pStages = stages;
    gpci.pVertexInputState = &vi; gpci.pInputAssemblyState = &ia;
    gpci.pRasterizationState = &rs; gpci.pDepthStencilState = &ds;
    gpci.layout = pl; gpci.renderPass = rp;
    VkPipeline pipe = 0;
    vkCreateGraphicsPipelines(dev, 0, 1, &gpci, NULL, &pipe);

    /* Command buffer */
    VkCommandPool pool = 0;
    VkCommandPoolCreateInfo cpci = { .sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO };
    vkCreateCommandPool(dev, &cpci, NULL, &pool);
    VkCommandBuffer cb = NULL;
    VkCommandBufferAllocateInfo cbai = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, NULL, pool, VK_COMMAND_BUFFER_LEVEL_PRIMARY, 1 };
    vkAllocateCommandBuffers(dev, &cbai, &cb);

    VkCommandBufferBeginInfo bi = { .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
    vkBeginCommandBuffer(cb, &bi);

    VkClearValue clears[2];
    clears[0].color.float32[0] = 0.06f; clears[0].color.float32[1] = 0.09f;
    clears[0].color.float32[2] = 0.16f; clears[0].color.float32[3] = 1.0f;
    clears[1].depthStencil.depth = 1.0f; clears[1].depthStencil.stencil = 0U;
    VkRenderPassBeginInfo rbi = { VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO, NULL, rp, fb, {{0,0},{VK_W,VK_H}}, 2, clears };
    vkCmdBeginRenderPass(cb, &rbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, pipe);
    VkViewport vp = { 0.0f, 0.0f, (float)VK_W, (float)VK_H, 0.0f, 1.0f };
    VkRect2D sc = { { 0, 0 }, { VK_W, VK_H } };
    vkCmdSetViewport(cb, 0, 1, &vp);
    vkCmdSetScissor(cb, 0, 1, &sc);
    VkDeviceSize off = 0ULL;
    vkCmdBindVertexBuffers(cb, 0, 1, &vbo, &off);
    vkCmdBindIndexBuffer(cb, ibo, 0ULL, VK_INDEX_TYPE_UINT16);
    /* Exercise signed base vertex and nonzero firstIndex independently. */
    vkCmdDrawIndexed(cb, 3, 1, 3, -3, 0);
    vkCmdDrawIndexed(cb, 3, 1, 0, 3, 0);
    vkCmdEndRenderPass(cb);

    VkBufferImageCopy bic = { 0ULL, 0U, 0U, { VK_IMAGE_ASPECT_COLOR_BIT, 0U, 0U, 1U }, {0,0,0}, {VK_W,VK_H,1} };
    vkCmdCopyImageToBuffer(cb, cimg, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, rb, 1, &bic);
    vkEndCommandBuffer(cb);

    VkFence fence = 0;
    VkFenceCreateInfo fci = { .sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
    vkCreateFence(dev, &fci, NULL, &fence);
    VkSubmitInfo si = { .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO };
    si.commandBufferCount = 1; si.pCommandBuffers = &cb;
    if (vkQueueSubmit(queue, 1, &si, fence) != VK_SUCCESS) { vk_log("[VK-3D] FAIL submit\n"); return 6; }
    vkWaitForFences(dev, 1, &fence, VK_TRUE, 1000000000ULL);
    vkQueueWaitIdle(queue);

    /* Verify BGRA8 readback pixels (B=0, G=1, R=2, A=3) */
    void *rbptr = NULL;
    vkMapMemory(dev, rbmem, 0, color_bytes, 0, &rbptr);
    const uint8_t *px = (const uint8_t *)rbptr;
    const uint8_t *pc = &px[(10 * VK_W + 10) * 4];
    const uint8_t *pm = &px[(120 * VK_W + 160) * 4];
    const uint8_t *pt = &px[(70 * VK_W + 100) * 4];
    const uint8_t *pf = &px[(190 * VK_W + 80) * 4];

    vk_log_px("[VK-3D] px clear", pc[2], pc[1], pc[0]);
    vk_log_px("[VK-3D] px center", pm[2], pm[1], pm[0]);
    vk_log_px("[VK-3D] px nearTop", pt[2], pt[1], pt[0]);
    vk_log_px("[VK-3D] px farL", pf[2], pf[1], pf[0]);

    int pass =
        vk_near_u8(pc[2], 15, 4) && vk_near_u8(pc[1], 23, 4) && vk_near_u8(pc[0], 41, 4) &&
        vk_near_u8(pm[2], 255, 4) && vk_near_u8(pm[1], 64, 4) && vk_near_u8(pm[0], 64, 4) &&
        vk_near_u8(pt[2], 255, 4) && vk_near_u8(pt[1], 64, 4) && vk_near_u8(pt[0], 64, 4) &&
        vk_near_u8(pf[2], 0, 4) && vk_near_u8(pf[1], 230, 4) && vk_near_u8(pf[0], 166, 4);

    /* Present BGRA8 framebuffer to scanout via Gpu/1 */
    {
        int64_t shm_h = rbt_pal_shm_create((color_bytes + 4095U) / 4096U, RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE);
        uint64_t va = 0ULL;
        if (shm_h > 0 && rbt_pal_shm_map(shm_h, 0ULL, 0U, (color_bytes + 4095U) / 4096U, RBT_PROT_READWRITE, &va) == 0 && va != 0ULL) {
            uint8_t *dst = (uint8_t *)(uintptr_t)va;
            for (uint32_t i = 0; i < color_bytes; i++) dst[i] = px[i];
            (void)rbt_pal_gpu_present(RBT_PAL_GPU_CAP_DEFAULT, shm_h, 0ULL, VK_W, VK_H);
            (void)rbt_pal_shm_unmap(dst);
            (void)rbt_pal_shm_close(shm_h);
        }
    }

    vkUnmapMemory(dev, rbmem);
    vkDestroyFence(dev, fence, NULL);
    vkDestroyCommandPool(dev, pool, NULL);
    vkDestroyPipeline(dev, pipe, NULL);
    vkDestroyPipelineLayout(dev, pl, NULL);
    vkDestroyFramebuffer(dev, fb, NULL);
    vkDestroyRenderPass(dev, rp, NULL);
    vkDestroyShaderModule(dev, fs, NULL);
    vkDestroyShaderModule(dev, vs, NULL);
    vkDestroyImageView(dev, dview, NULL);
    vkDestroyImageView(dev, cview, NULL);
    vkDestroyImage(dev, dimg, NULL);
    vkDestroyImage(dev, cimg, NULL);
    vkFreeMemory(dev, rbmem, NULL);
    vkFreeMemory(dev, imem, NULL);
    vkFreeMemory(dev, vmem, NULL);
    vkDestroyBuffer(dev, rb, NULL);
    vkDestroyBuffer(dev, ibo, NULL);
    vkDestroyBuffer(dev, vbo, NULL);
    vkDestroyDevice(dev, NULL);
    vkDestroyInstance(inst, NULL);

    if (pass) {
        vk_log("[VK-3D] PASS\n");
        return 0;
    }
    vk_log("[VK-3D] FAIL pixel mismatch\n");
    return 7;
}

#ifndef RBT_GPU_DEMO_NO_MAIN
int main(void) {
    return vk_3d_demo_main();
}
#endif
