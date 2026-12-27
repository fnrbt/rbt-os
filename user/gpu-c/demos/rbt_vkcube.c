/* Thin rbt-os freestanding Vulkan 1.1 harness for official Khronos vkcube!
 *
 * Uses UNMODIFIED upstream Khronos Vulkan-Tools files:
 *   - upstream/cube.vert.inc  (real pre-compiled SPIR-V bytecode)
 *   - upstream/cube.frag.inc  (real pre-compiled SPIR-V bytecode)
 *   - upstream/lunarg.ppm.h   (real 256x256 LunarG PPM texture)
 *   - upstream/linmath.h      (real Khronos MVP matrix math)
 *
 * Renders 80 deterministic animated frames (~4.5 deg/frame full 360 deg spin),
 * logs "[FRAME %03d]" to serial after each present, and paces frames to ~300ms
 * for zero-drop deterministic host capture encoded at 30fps.
 */
#include <vulkan/vulkan.h>
#include <stdint.h>
#include <stddef.h>
#include "rbt_pal.h"

/* Upstream linmath.h uses sinf/cosf/sqrtf/tanf and memcpy */
#include "compat/math.h"
#include "compat/string.h"
#include "upstream/linmath.h"

/* Upstream pre-compiled SPIR-V bytecode */
static const uint32_t g_cube_vs_spv[] = {
#include "upstream/cube.vert.inc"
};
static const uint32_t g_cube_fs_spv[] = {
#include "upstream/cube.frag.inc"
};

/* Upstream 256x256 P6 PPM texture */
#include "upstream/lunarg.ppm.h"

/* Official Khronos Vulkan-Tools cube.c geometry (36 vertices, 12 triangles) */
static const float g_vertex_buffer_data[] = {
    -1.0f,-1.0f,-1.0f,  /* -X side */
    -1.0f,-1.0f, 1.0f,
    -1.0f, 1.0f, 1.0f,
    -1.0f, 1.0f, 1.0f,
    -1.0f, 1.0f,-1.0f,
    -1.0f,-1.0f,-1.0f,

    -1.0f,-1.0f,-1.0f,  /* -Z side */
     1.0f, 1.0f,-1.0f,
     1.0f,-1.0f,-1.0f,
    -1.0f,-1.0f,-1.0f,
    -1.0f, 1.0f,-1.0f,
     1.0f, 1.0f,-1.0f,

    -1.0f,-1.0f,-1.0f,  /* -Y side */
     1.0f,-1.0f,-1.0f,
     1.0f,-1.0f, 1.0f,
    -1.0f,-1.0f,-1.0f,
     1.0f,-1.0f, 1.0f,
    -1.0f,-1.0f, 1.0f,

    -1.0f, 1.0f,-1.0f,  /* +Y side */
    -1.0f, 1.0f, 1.0f,
     1.0f, 1.0f, 1.0f,
    -1.0f, 1.0f,-1.0f,
     1.0f, 1.0f, 1.0f,
     1.0f, 1.0f,-1.0f,

     1.0f, 1.0f,-1.0f,  /* +X side */
     1.0f, 1.0f, 1.0f,
     1.0f,-1.0f, 1.0f,
     1.0f,-1.0f, 1.0f,
     1.0f,-1.0f,-1.0f,
     1.0f, 1.0f,-1.0f,

    -1.0f, 1.0f, 1.0f,  /* +Z side */
    -1.0f,-1.0f, 1.0f,
     1.0f, 1.0f, 1.0f,
    -1.0f,-1.0f, 1.0f,
     1.0f,-1.0f, 1.0f,
     1.0f, 1.0f, 1.0f,
};

static const float g_uv_buffer_data[] = {
    0.0f, 1.0f,  /* -X side */
    1.0f, 1.0f,
    1.0f, 0.0f,
    1.0f, 0.0f,
    0.0f, 0.0f,
    0.0f, 1.0f,

    1.0f, 1.0f,  /* -Z side */
    0.0f, 0.0f,
    0.0f, 1.0f,
    1.0f, 1.0f,
    1.0f, 0.0f,
    0.0f, 0.0f,

    1.0f, 0.0f,  /* -Y side */
    1.0f, 1.0f,
    0.0f, 1.0f,
    1.0f, 0.0f,
    0.0f, 1.0f,
    0.0f, 0.0f,

    1.0f, 0.0f,  /* +Y side */
    0.0f, 0.0f,
    0.0f, 1.0f,
    1.0f, 0.0f,
    0.0f, 1.0f,
    1.0f, 1.0f,

    1.0f, 0.0f,  /* +X side */
    0.0f, 0.0f,
    0.0f, 1.0f,
    0.0f, 1.0f,
    1.0f, 1.0f,
    1.0f, 0.0f,

    0.0f, 0.0f,  /* +Z side */
    0.0f, 1.0f,
    1.0f, 0.0f,
    0.0f, 1.0f,
    1.0f, 1.0f,
    1.0f, 0.0f,
};

struct vkcube_uniform_data {
    mat4x4 mvp;
    float  position[12 * 3][4];
    float  attr[12 * 3][4];
};

#define VK_W 512U
#define VK_H 384U
#define TEX_W 256U
#define TEX_H 256U
#define DEMO_FRAMES 80
#define FRAME_PACE_MS 450ULL
#define WARMUP_MS     4000ULL

static void vk_log(const char *s) {
    size_t n = 0;
    while (s[n]) n++;
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, s, n);
}

static void vk_log_frame(int idx) {
    char buf[32];
    buf[0] = '['; buf[1] = 'F'; buf[2] = 'R'; buf[3] = 'A'; buf[4] = 'M'; buf[5] = 'E'; buf[6] = ' ';
    buf[7] = (char)('0' + (idx / 100) % 10);
    buf[8] = (char)('0' + (idx / 10) % 10);
    buf[9] = (char)('0' + idx % 10);
    buf[10] = ']'; buf[11] = '\n';
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, buf, 12);
}

static uint64_t g_spins_per_ms = 200000ULL;

static void calibrate_spin(void) {
    uint64_t t0 = 0ULL, t1 = 0ULL;
    if (rbt_pal_clock_now_ns(&t0) != 0) return;
    for (volatile uint64_t i = 0; i < 20000000ULL; i++) {}
    if (rbt_pal_clock_now_ns(&t1) != 0 || t1 <= t0) return;
    uint64_t dt_ns = t1 - t0;
    uint64_t spm = (20000000ULL * 1000000ULL) / dt_ns;
    if (spm < 20000ULL) spm = 20000ULL;
    if (spm > 5000000ULL) spm = 5000000ULL;
    g_spins_per_ms = spm;
}

static void sleep_ms(uint64_t ms) {
    uint64_t n = ms * g_spins_per_ms;
    for (volatile uint64_t i = 0; i < n; i++) {}
}

/* Parse P6 PPM from upstream lunarg_ppm[] into tightly packed RGBA8 pixels. */
static int decode_lunarg_ppm(uint8_t *rgba_out, uint32_t expected_w, uint32_t expected_h) {
    const uint8_t *p = lunarg_ppm;
    const uint8_t *end = lunarg_ppm + sizeof(lunarg_ppm);
    if (p + 15 >= end || p[0] != 'P' || p[1] != '6') return -1;
    p += 2;
    /* Skip 3 whitespace-separated integers: width, height, maxval */
    uint32_t vals[3] = { 0U, 0U, 0U };
    for (int i = 0; i < 3; i++) {
        while (p < end && (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r')) p++;
        while (p < end && *p >= '0' && *p <= '9') {
            vals[i] = vals[i] * 10U + (uint32_t)(*p - '0');
            p++;
        }
    }
    if (p < end) p++; /* single whitespace byte after maxval */
    if (vals[0] != expected_w || vals[1] != expected_h) return -1;
    uint32_t npix = expected_w * expected_h;
    if ((size_t)(end - p) < (size_t)npix * 3U) return -1;
    for (uint32_t i = 0; i < npix; i++) {
        rgba_out[i * 4U + 0U] = p[i * 3U + 0U];
        rgba_out[i * 4U + 1U] = p[i * 3U + 1U];
        rgba_out[i * 4U + 2U] = p[i * 3U + 2U];
        rgba_out[i * 4U + 3U] = 255U;
    }
    return 0;
}

static uint8_t g_tex_rgba[TEX_W * TEX_H * 4U];

int main(void) {
    (void)lunarg_ppm_len;
    vk_log("[VKCUBE] start\n");

    if (decode_lunarg_ppm(g_tex_rgba, TEX_W, TEX_H) != 0) {
        vk_log("[VKCUBE] FAIL lunarg.ppm decode\n");
        return 1;
    }

    VkInstance inst = NULL;
    VkInstanceCreateInfo ici = { .sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
    if (vkCreateInstance(&ici, NULL, &inst) != VK_SUCCESS) { vk_log("[VKCUBE] FAIL inst\n"); return 2; }

    uint32_t pd_cnt = 1U;
    VkPhysicalDevice pd = NULL;
    if (vkEnumeratePhysicalDevices(inst, &pd_cnt, &pd) != VK_SUCCESS || pd_cnt < 1U) {
        vk_log("[VKCUBE] FAIL physdev\n"); return 3;
    }

    float prio = 1.0f;
    VkDeviceQueueCreateInfo qci = { VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, NULL, 0, 0, 1, &prio };
    VkDeviceCreateInfo dci = { .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .queueCreateInfoCount = 1, .pQueueCreateInfos = &qci };
    VkDevice dev = NULL;
    if (vkCreateDevice(pd, &dci, NULL, &dev) != VK_SUCCESS) { vk_log("[VKCUBE] FAIL device\n"); return 4; }
    VkQueue queue = NULL;
    vkGetDeviceQueue(dev, 0, 0, &queue);

    /* Allocate UBO, texture staging, and readback+upload Shm buffer */
    uint32_t color_bytes = VK_W * VK_H * 4U;
    uint32_t tex_bytes = TEX_W * TEX_H * 4U;
    VkBuffer ubo = 0, tex_stage = 0, rb = 0;
    VkBufferCreateInfo bci = { .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO };
    bci.size = sizeof(struct vkcube_uniform_data); bci.usage = VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT;
    vkCreateBuffer(dev, &bci, NULL, &ubo);
    bci.size = tex_bytes; bci.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    vkCreateBuffer(dev, &bci, NULL, &tex_stage);
    /* Room for color readback + 256x256 RGBA8 texture upload staging */
    bci.size = color_bytes + tex_bytes + 65536U; bci.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    vkCreateBuffer(dev, &bci, NULL, &rb);

    VkMemoryRequirements mr;
    VkMemoryAllocateInfo mai = { .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
    VkDeviceMemory umem = 0, tsmem = 0, rbmem = 0;
    vkGetBufferMemoryRequirements(dev, ubo, &mr); mai.allocationSize = mr.size;
    vkAllocateMemory(dev, &mai, NULL, &umem); vkBindBufferMemory(dev, ubo, umem, 0);
    vkGetBufferMemoryRequirements(dev, tex_stage, &mr); mai.allocationSize = mr.size;
    vkAllocateMemory(dev, &mai, NULL, &tsmem); vkBindBufferMemory(dev, tex_stage, tsmem, 0);
    vkGetBufferMemoryRequirements(dev, rb, &mr); mai.allocationSize = mr.size;
    vkAllocateMemory(dev, &mai, NULL, &rbmem); vkBindBufferMemory(dev, rb, rbmem, 0);

    /* Upload LunarG RGBA8 texture into staging buffer */
    void *ptr = NULL;
    vkMapMemory(dev, tsmem, 0, tex_bytes, 0, &ptr);
    memcpy(ptr, g_tex_rgba, tex_bytes);
    vkUnmapMemory(dev, tsmem);

    /* Color, depth, and sampled texture images + views */
    VkImageCreateInfo imci = { .sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO };
    imci.imageType = VK_IMAGE_TYPE_2D; imci.extent = (VkExtent3D){ VK_W, VK_H, 1 };
    imci.mipLevels = 1; imci.arrayLayers = 1; imci.samples = VK_SAMPLE_COUNT_1_BIT;
    imci.format = VK_FORMAT_B8G8R8A8_UNORM;
    imci.usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
    VkImage cimg = 0, dimg = 0, timg = 0;
    vkCreateImage(dev, &imci, NULL, &cimg);
    imci.format = VK_FORMAT_D32_SFLOAT; imci.usage = VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT;
    vkCreateImage(dev, &imci, NULL, &dimg);
    imci.extent = (VkExtent3D){ TEX_W, TEX_H, 1 };
    imci.format = VK_FORMAT_R8G8B8A8_UNORM;
    imci.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    vkCreateImage(dev, &imci, NULL, &timg);

    VkImageViewCreateInfo vci = { .sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO };
    vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vci.image = cimg; vci.format = VK_FORMAT_B8G8R8A8_UNORM;
    VkImageView cview = 0, dview = 0, tview = 0;
    vkCreateImageView(dev, &vci, NULL, &cview);
    vci.image = dimg; vci.format = VK_FORMAT_D32_SFLOAT;
    vkCreateImageView(dev, &vci, NULL, &dview);
    vci.image = timg; vci.format = VK_FORMAT_R8G8B8A8_UNORM;
    vkCreateImageView(dev, &vci, NULL, &tview);

    /* Sampler & Descriptor Set */
    VkSamplerCreateInfo sci = { .sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO };
    sci.magFilter = VK_FILTER_LINEAR;
    sci.minFilter = VK_FILTER_LINEAR;
    sci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    VkSampler sampler = 0;
    vkCreateSampler(dev, &sci, NULL, &sampler);

    VkDescriptorSetLayoutBinding bindings[2] = {
        { 0, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1, VK_SHADER_STAGE_VERTEX_BIT, NULL },
        { 1, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL },
    };
    VkDescriptorSetLayoutCreateInfo dslci = { .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO };
    dslci.bindingCount = 2; dslci.pBindings = bindings;
    VkDescriptorSetLayout dsl = 0;
    vkCreateDescriptorSetLayout(dev, &dslci, NULL, &dsl);

    VkDescriptorPoolSize pools[2] = {
        { VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1 },
        { VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1 },
    };
    VkDescriptorPoolCreateInfo dpci = { .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO };
    dpci.maxSets = 1; dpci.poolSizeCount = 2; dpci.pPoolSizes = pools;
    VkDescriptorPool dpool = 0;
    vkCreateDescriptorPool(dev, &dpci, NULL, &dpool);

    VkDescriptorSetAllocateInfo dsai = { .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO };
    dsai.descriptorPool = dpool; dsai.descriptorSetCount = 1; dsai.pSetLayouts = &dsl;
    VkDescriptorSet dset = 0;
    vkAllocateDescriptorSets(dev, &dsai, &dset);

    VkDescriptorBufferInfo dbi = { ubo, 0ULL, sizeof(struct vkcube_uniform_data) };
    VkDescriptorImageInfo dii = { sampler, tview, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
    VkWriteDescriptorSet writes[2] = {
        { VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, dset, 0, 0, 1, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, NULL, &dbi, NULL },
        { VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, NULL, dset, 1, 0, 1, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, &dii, NULL, NULL },
    };
    vkUpdateDescriptorSets(dev, 2, writes, 0, NULL);

    /* Real upstream Khronos SPIR-V shader modules */
    VkShaderModuleCreateInfo smci = { .sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO };
    VkShaderModule vs = 0, fs = 0;
    smci.codeSize = sizeof(g_cube_vs_spv); smci.pCode = g_cube_vs_spv;
    if (vkCreateShaderModule(dev, &smci, NULL, &vs) != VK_SUCCESS) { vk_log("[VKCUBE] FAIL VS spv\n"); return 5; }
    smci.codeSize = sizeof(g_cube_fs_spv); smci.pCode = g_cube_fs_spv;
    if (vkCreateShaderModule(dev, &smci, NULL, &fs) != VK_SUCCESS) { vk_log("[VKCUBE] FAIL FS spv\n"); return 6; }

    /* RenderPass + Framebuffer + Pipeline */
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

    VkPipelineLayoutCreateInfo plci = { .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO };
    plci.setLayoutCount = 1; plci.pSetLayouts = &dsl;
    VkPipelineLayout pl = 0;
    vkCreatePipelineLayout(dev, &plci, NULL, &pl);

    VkPipelineShaderStageCreateInfo stages[2] = {
        { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_VERTEX_BIT, vs, "main", NULL },
        { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, NULL, 0, VK_SHADER_STAGE_FRAGMENT_BIT, fs, "main", NULL },
    };
    VkPipelineVertexInputStateCreateInfo vi = { .sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO };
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

    VkCommandPool pool = 0;
    VkCommandPoolCreateInfo cpci = { .sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO };
    vkCreateCommandPool(dev, &cpci, NULL, &pool);
    VkCommandBuffer cb = NULL;
    VkCommandBufferAllocateInfo cbai = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, NULL, pool, VK_COMMAND_BUFFER_LEVEL_PRIMARY, 1 };
    vkAllocateCommandBuffers(dev, &cbai, &cb);

    /* Init submit: copy staging LunarG texture -> sampled VkImage */
    VkCommandBufferBeginInfo bi = { .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
    vkBeginCommandBuffer(cb, &bi);
    VkBufferImageCopy tcopy = { 0ULL, 0U, 0U, { VK_IMAGE_ASPECT_COLOR_BIT, 0U, 0U, 1U }, {0,0,0}, {TEX_W,TEX_H,1} };
    vkCmdCopyBufferToImage(cb, tex_stage, timg, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &tcopy);
    vkEndCommandBuffer(cb);
    VkSubmitInfo si = { .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO };
    si.commandBufferCount = 1; si.pCommandBuffers = &cb;
    vkQueueSubmit(queue, 1, &si, 0);

    /* Populate static cube positions & UVs in UBO */
    void *uboptr = NULL;
    vkMapMemory(dev, umem, 0, sizeof(struct vkcube_uniform_data), 0, &uboptr);
    struct vkcube_uniform_data *ud = (struct vkcube_uniform_data *)uboptr;
    for (int i = 0; i < 36; i++) {
        ud->position[i][0] = g_vertex_buffer_data[i * 3 + 0];
        ud->position[i][1] = g_vertex_buffer_data[i * 3 + 1];
        ud->position[i][2] = g_vertex_buffer_data[i * 3 + 2];
        ud->position[i][3] = 1.0f;
        ud->attr[i][0] = g_uv_buffer_data[i * 2 + 0];
        ud->attr[i][1] = g_uv_buffer_data[i * 2 + 1];
        ud->attr[i][2] = 0.0f;
        ud->attr[i][3] = 0.0f;
    }

    /* Official Khronos vkcube camera matrices using upstream linmath.h */
    mat4x4 proj_mat, view_mat, model_mat, vp_mat;
    vec3 eye = { 0.0f, 3.0f, 5.0f };
    vec3 origin = { 0.0f, 0.0f, 0.0f };
    vec3 up = { 0.0f, 1.0f, 0.0f };
    mat4x4_perspective(proj_mat, (float)(45.0 * M_PI / 180.0), (float)VK_W / (float)VK_H, 0.1f, 100.0f);
    /* Flip Y for top-down framebuffer (matching Vulkan clip space) */
    for (int c = 0; c < 4; c++) proj_mat[c][1] = -proj_mat[c][1];
    mat4x4_look_at(view_mat, eye, origin, up);
    mat4x4_mul(vp_mat, proj_mat, view_mat);

    /* Present SHM buffer */
    size_t pres_pages = (color_bytes + 4095U) / 4096U;
    int64_t pres_shm = rbt_pal_shm_create(pres_pages, RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE);
    uint64_t pres_va = 0ULL;
    if (pres_shm <= 0 || rbt_pal_shm_map(pres_shm, 0ULL, 0U, pres_pages, RBT_PROT_READWRITE, &pres_va) != 0) {
        vk_log("[VKCUBE] FAIL present shm\n"); return 7;
    }
    uint8_t *pres_ptr = (uint8_t *)(uintptr_t)pres_va;
    void *rbptr = NULL;
    vkMapMemory(dev, rbmem, 0, color_bytes, 0, &rbptr);

    VkFence fence = 0;
    VkFenceCreateInfo fci = { .sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
    vkCreateFence(dev, &fci, NULL, &fence);

    /* Let boot-time gfxDemoAnimate finish before frame capture begins. */
    calibrate_spin();
    sleep_ms(WARMUP_MS);

    for (int f = 0; f < DEMO_FRAMES; f++) {
        /* Spin cube 4.5 deg per frame around Y (full 360 deg loop) */
        mat4x4 tmp;
        float spin_rad = (float)((double)f * 4.5 * M_PI / 180.0);
        mat4x4_identity(model_mat);
        mat4x4_rotate(tmp, model_mat, 0.0f, 1.0f, 0.0f, spin_rad);
        mat4x4_mul(ud->mvp, vp_mat, tmp);

        vkBeginCommandBuffer(cb, &bi);
        VkClearValue clears[2];
        clears[0].color.float32[0] = 0.2f; clears[0].color.float32[1] = 0.2f;
        clears[0].color.float32[2] = 0.2f; clears[0].color.float32[3] = 1.0f;
        clears[1].depthStencil.depth = 1.0f; clears[1].depthStencil.stencil = 0U;
        VkRenderPassBeginInfo rbi = { VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO, NULL, rp, fb, {{0,0},{VK_W,VK_H}}, 2, clears };
        vkCmdBeginRenderPass(cb, &rbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, pipe);
        vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, pl, 0, 1, &dset, 0, NULL);
        VkViewport vp = { 0.0f, 0.0f, (float)VK_W, (float)VK_H, 0.0f, 1.0f };
        VkRect2D sc = { { 0, 0 }, { VK_W, VK_H } };
        vkCmdSetViewport(cb, 0, 1, &vp);
        vkCmdSetScissor(cb, 0, 1, &sc);
        vkCmdDraw(cb, 36, 1, 0, 0);
        vkCmdEndRenderPass(cb);

        VkBufferImageCopy bic = { 0ULL, 0U, 0U, { VK_IMAGE_ASPECT_COLOR_BIT, 0U, 0U, 1U }, {0,0,0}, {VK_W,VK_H,1} };
        vkCmdCopyImageToBuffer(cb, cimg, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, rb, 1, &bic);
        vkEndCommandBuffer(cb);

        vkResetFences(dev, 1, &fence);
        if (vkQueueSubmit(queue, 1, &si, fence) != VK_SUCCESS) {
            vk_log("[VKCUBE] FAIL vkQueueSubmit\n");
            return 8;
        }
        vkWaitForFences(dev, 1, &fence, VK_TRUE, 1000000000ULL);
        memcpy(pres_ptr, rbptr, color_bytes);
        /* Log BEFORE present so the kernel console band mirror flushes first,
         * then rbt_pal_gpu_present overwrites the entire scanout cleanly. */
        vk_log_frame(f);
        sleep_ms(25);
        (void)rbt_pal_gpu_present(RBT_PAL_GPU_CAP_DEFAULT, pres_shm, 0ULL, VK_W, VK_H);
        sleep_ms(FRAME_PACE_MS);
    }

    vk_log("[VKCUBE] DONE PASS\n");
    vkUnmapMemory(dev, rbmem);
    vkUnmapMemory(dev, umem);
    (void)rbt_pal_shm_unmap(pres_ptr);
    (void)rbt_pal_shm_close(pres_shm);
    vkDestroyFence(dev, fence, NULL);
    vkDestroyCommandPool(dev, pool, NULL);
    vkDestroyPipeline(dev, pipe, NULL);
    vkDestroyPipelineLayout(dev, pl, NULL);
    vkDestroyFramebuffer(dev, fb, NULL);
    vkDestroyRenderPass(dev, rp, NULL);
    vkDestroyShaderModule(dev, fs, NULL);
    vkDestroyShaderModule(dev, vs, NULL);
    vkDestroySampler(dev, sampler, NULL);
    vkDestroyDescriptorPool(dev, dpool, NULL);
    vkDestroyDescriptorSetLayout(dev, dsl, NULL);
    vkDestroyImageView(dev, tview, NULL);
    vkDestroyImageView(dev, dview, NULL);
    vkDestroyImageView(dev, cview, NULL);
    vkDestroyImage(dev, timg, NULL);
    vkDestroyImage(dev, dimg, NULL);
    vkDestroyImage(dev, cimg, NULL);
    vkFreeMemory(dev, rbmem, NULL);
    vkFreeMemory(dev, tsmem, NULL);
    vkFreeMemory(dev, umem, NULL);
    vkDestroyBuffer(dev, rb, NULL);
    vkDestroyBuffer(dev, tex_stage, NULL);
    vkDestroyBuffer(dev, ubo, NULL);
    vkDestroyDevice(dev, NULL);
    vkDestroyInstance(inst, NULL);
    return 0;
}
