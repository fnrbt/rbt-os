#include <vulkan/vulkan.h>
#include "rbt_virgl_proto.h"
#include "spirv_tgsi.h"
#include "rbt_pal.h"

struct VkInstance_T { int used; };
struct VkPhysicalDevice_T { int used; };
struct VkDevice_T { int used; };
struct VkQueue_T { int used; };

#define VK_MAX_MEMS    16
#define VK_MAX_BUFS    16
#define VK_MAX_IMGS    16
#define VK_MAX_VIEWS   16
#define VK_MAX_SHADERS 16
#define VK_MAX_PIPES   8
#define VK_MAX_RPS     8
#define VK_MAX_FBS     8
#define VK_MAX_CMDS    8
#define VK_MAX_DRAWS   16
#define VK_MAX_FENCES  8
#define VK_MAX_SAMPLERS 8
#define VK_MAX_DSETS   8
#define VK_MAX_TEX_SLOTS 2
#define VK_MAX_TEX_BYTES (256U * 256U * 4U)

typedef struct vk_mem {
    int      used;
    uint64_t size;
    int64_t  shm_handle;
    uint8_t *ptr;
    int      is_shm;
} vk_mem_t;

typedef struct vk_buf {
    int                used;
    uint64_t           size;
    VkBufferUsageFlags usage;
    uint64_t           mem_idx;
    uint64_t           mem_off;
} vk_buf_t;

typedef struct vk_img {
    int               used;
    VkFormat          format;
    uint32_t          width, height;
    VkImageUsageFlags usage;
    uint64_t          mem_idx;
    uint64_t          mem_off;
    int               tex_slot;
    uint32_t          tex_bytes;
} vk_img_t;

typedef struct vk_sampler {
    int      used;
    int      min_linear, mag_linear;
    int      clamp_s, clamp_t;
} vk_sampler_t;

typedef struct vk_dset {
    int       used;
    VkBuffer  ubo_buf;
    uint64_t  ubo_off;
    uint64_t  ubo_range;
    VkSampler sampler;
    VkImage   tex_img;
} vk_dset_t;

typedef struct vk_view {
    int     used;
    VkImage img;
} vk_view_t;

typedef struct vk_shader {
    int              used;
    rbt_spirv_info_t info;
    char             tgsi[16384];
} vk_shader_t;

typedef struct vk_rp {
    int      used;
    uint32_t attach_count;
    VkFormat color_fmt;
    VkFormat depth_fmt;
    int      has_depth;
} vk_rp_t;

typedef struct vk_pipe {
    int                               used;
    VkShaderModule                    vs;
    VkShaderModule                    fs;
    VkPrimitiveTopology               topology;
    VkCullModeFlags                   cull_mode;
    VkFrontFace                       front_face;
    int                               depth_test;
    int                               depth_write;
    VkCompareOp                       depth_op;
    uint32_t                          vb_stride;
    uint32_t                          attr_count;
    VkVertexInputAttributeDescription attrs[8];
} vk_pipe_t;

typedef struct vk_fb {
    int      used;
    uint32_t width, height;
    VkImage  color_img;
    VkImage  depth_img;
} vk_fb_t;

typedef struct vk_draw {
    int        indexed;
    VkPipeline pipe;
    VkBuffer   vbo;
    uint64_t   vbo_off;
    VkBuffer   ibo;
    uint64_t   ibo_off;
    VkIndexType index_type;
    VkDescriptorSet dset;
    uint32_t   count;
    uint32_t   first;
    uint32_t   instances;
    uint32_t   first_instance;
    int32_t    bias;
    VkViewport vp;
    VkRect2D   sc;
} vk_draw_t;

struct VkCommandBuffer_T {
    int          used;
    int          recording;
    VkFramebuffer fb;
    VkRenderPass rp;
    VkViewport   cur_vp;
    VkRect2D     cur_sc;
    VkPipeline   cur_pipe;
    VkBuffer     cur_vbo;
    uint64_t     cur_vbo_off;
    VkBuffer     cur_ibo;
    uint64_t     cur_ibo_off;
    VkIndexType  cur_itype;
    VkDescriptorSet cur_dset;
    float        clear_r, clear_g, clear_b, clear_a;
    float        clear_depth;
    int          has_clear;
    vk_draw_t    draws[VK_MAX_DRAWS];
    uint32_t     num_draws;
    VkImage      copy_src;
    VkBuffer     copy_dst;
    uint64_t     copy_off;
    int          has_copy;
    VkBuffer     b2i_src;
    VkImage      b2i_dst;
    uint64_t     b2i_off;
    uint32_t     b2i_w, b2i_h;
    int          has_b2i;
};

static struct VkInstance_T       g_inst;
static struct VkPhysicalDevice_T g_phys;
static struct VkDevice_T         g_dev;
static struct VkQueue_T          g_queue;
static vk_mem_t                  g_mems[VK_MAX_MEMS];
static vk_buf_t                  g_bufs[VK_MAX_BUFS];
static vk_img_t                  g_imgs[VK_MAX_IMGS];
static vk_view_t                 g_views[VK_MAX_VIEWS];
static vk_shader_t               g_shaders[VK_MAX_SHADERS];
static vk_rp_t                   g_rps[VK_MAX_RPS];
static vk_pipe_t                 g_pipes[VK_MAX_PIPES];
static vk_fb_t                   g_fbs[VK_MAX_FBS];
static vk_sampler_t              g_samplers[VK_MAX_SAMPLERS];
static vk_dset_t                 g_dsets[VK_MAX_DSETS];
static struct VkCommandBuffer_T  g_cmds[VK_MAX_CMDS];
static int                       g_fences[VK_MAX_FENCES];
static uint32_t                  g_vk_stream[RBT_VIRGL_MAX_WORDS];
static uint8_t                   g_tex_pool[VK_MAX_TEX_SLOTS][VK_MAX_TEX_BYTES];
static int                       g_tex_pool_used[VK_MAX_TEX_SLOTS];

static uint32_t vk_to_pipe_func(VkCompareOp op) {
    return (uint32_t)op & 7U;
}

static uint32_t vk_to_pipe_prim(VkPrimitiveTopology t) {
    if (t == VK_PRIMITIVE_TOPOLOGY_TRIANGLE_STRIP) return RBT_PIPE_PRIM_TRIANGLE_STRIP;
    if (t == VK_PRIMITIVE_TOPOLOGY_TRIANGLE_FAN) return RBT_PIPE_PRIM_TRIANGLE_FAN;
    return RBT_PIPE_PRIM_TRIANGLES;
}

static uint32_t vk_fmt_virgl(VkFormat f) {
    switch (f) {
        case VK_FORMAT_R32G32_SFLOAT:       return RBT_VIRGL_FMT_R32G32_FLOAT;
        case VK_FORMAT_R32G32B32_SFLOAT:    return RBT_VIRGL_FMT_R32G32B32_FLOAT;
        case VK_FORMAT_R32G32B32A32_SFLOAT: return RBT_VIRGL_FMT_R32G32B32A32_FLOAT;
        case VK_FORMAT_R8G8B8A8_UNORM:      return RBT_VIRGL_FMT_R8G8B8A8_UNORM;
        case VK_FORMAT_B8G8R8A8_UNORM:      return RBT_VIRGL_FMT_B8G8R8A8_UNORM;
        case VK_FORMAT_D32_SFLOAT:          return RBT_VIRGL_FMT_Z32_FLOAT;
        default:                            return RBT_VIRGL_FMT_R32G32B32A32_FLOAT;
    }
}

VkResult vkCreateInstance(const VkInstanceCreateInfo *ci, const VkAllocationCallbacks *a, VkInstance *out) {
    (void)ci; (void)a;
    if (!out) return VK_ERROR_INITIALIZATION_FAILED;
    g_inst.used = 1;
    *out = &g_inst;
    return VK_SUCCESS;
}

void vkDestroyInstance(VkInstance inst, const VkAllocationCallbacks *a) {
    (void)inst; (void)a;
    g_inst.used = 0;
}

VkResult vkEnumeratePhysicalDevices(VkInstance inst, uint32_t *count, VkPhysicalDevice *devs) {
    (void)inst;
    if (!count) return VK_ERROR_INITIALIZATION_FAILED;
    if (!devs) { *count = 1U; return VK_SUCCESS; }
    if (*count >= 1U) { g_phys.used = 1; devs[0] = &g_phys; *count = 1U; }
    return VK_SUCCESS;
}

void vkGetPhysicalDeviceProperties(VkPhysicalDevice pd, VkPhysicalDeviceProperties *props) {
    (void)pd;
    if (!props) return;
    rbt_gpu_memset(props, 0, sizeof(*props));
    props->apiVersion = VK_API_VERSION_1_1;
    props->driverVersion = 1U;
    props->vendorID = 0x1AF4U;
    props->deviceID = 0x1050U;
    props->deviceType = 2U; /* DISCRETE_GPU / VirGL */
    rbt_gpu_strcpy_lim(props->deviceName, sizeof(props->deviceName), "rbt-os VirGL3D Vulkan");
}

void vkGetPhysicalDeviceQueueFamilyProperties(VkPhysicalDevice pd, uint32_t *count, VkQueueFamilyProperties *props) {
    (void)pd;
    if (!count) return;
    if (!props) { *count = 1U; return; }
    if (*count >= 1U) {
        rbt_gpu_memset(&props[0], 0, sizeof(props[0]));
        props[0].queueFlags = VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_TRANSFER_BIT;
        props[0].queueCount = 1U;
        *count = 1U;
    }
}

void vkGetPhysicalDeviceMemoryProperties(VkPhysicalDevice pd, VkPhysicalDeviceMemoryProperties *mp) {
    (void)pd;
    if (!mp) return;
    rbt_gpu_memset(mp, 0, sizeof(*mp));
    mp->memoryTypeCount = 1U;
    mp->memoryTypes[0].propertyFlags = VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT |
                                       VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT |
                                       VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    mp->memoryTypes[0].heapIndex = 0U;
    mp->memoryHeapCount = 1U;
    mp->memoryHeaps[0].size = 64ULL * 1024ULL * 1024ULL;
    mp->memoryHeaps[0].flags = 1U;
}

VkResult vkCreateDevice(VkPhysicalDevice pd, const VkDeviceCreateInfo *ci, const VkAllocationCallbacks *a, VkDevice *out) {
    (void)pd; (void)ci; (void)a;
    if (!out) return VK_ERROR_INITIALIZATION_FAILED;
    g_dev.used = 1;
    g_queue.used = 1;
    *out = &g_dev;
    return VK_SUCCESS;
}

void vkDestroyDevice(VkDevice dev, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    g_dev.used = 0;
}

void vkGetDeviceQueue(VkDevice dev, uint32_t qfi, uint32_t qi, VkQueue *out) {
    (void)dev; (void)qfi; (void)qi;
    if (out) *out = &g_queue;
}

VkResult vkCreateBuffer(VkDevice dev, const VkBufferCreateInfo *ci, const VkAllocationCallbacks *a, VkBuffer *out) {
    (void)dev; (void)a;
    if (!ci || !out) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t i = 1; i < VK_MAX_BUFS; i++) {
        if (!g_bufs[i].used) {
            rbt_gpu_memset(&g_bufs[i], 0, sizeof(g_bufs[i]));
            g_bufs[i].used = 1;
            g_bufs[i].size = ci->size;
            g_bufs[i].usage = ci->usage;
            *out = (VkBuffer)i;
            return VK_SUCCESS;
        }
    }
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

void vkDestroyBuffer(VkDevice dev, VkBuffer buf, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (buf > 0 && buf < VK_MAX_BUFS) g_bufs[buf].used = 0;
}

void vkGetBufferMemoryRequirements(VkDevice dev, VkBuffer buf, VkMemoryRequirements *req) {
    (void)dev;
    if (!req || buf == 0 || buf >= VK_MAX_BUFS) return;
    req->size = (g_bufs[buf].size + 4095ULL) & ~4095ULL;
    req->alignment = 4096ULL;
    req->memoryTypeBits = 1U;
}

VkResult vkAllocateMemory(VkDevice dev, const VkMemoryAllocateInfo *ai, const VkAllocationCallbacks *a, VkDeviceMemory *out) {
    (void)dev; (void)a;
    if (!ai || !out || ai->allocationSize == 0ULL) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
    size_t pages = (size_t)((ai->allocationSize + 4095ULL) / 4096ULL);
    int64_t shm_h = rbt_pal_shm_create(pages, RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE);
    if (shm_h <= 0) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
    uint64_t va = 0ULL;
    if (rbt_pal_shm_map(shm_h, 0ULL, 0U, pages, RBT_PROT_READWRITE, &va) != 0 || va == 0ULL) {
        (void)rbt_pal_shm_close(shm_h);
        return VK_ERROR_OUT_OF_DEVICE_MEMORY;
    }
    for (uint32_t i = 1; i < VK_MAX_MEMS; i++) {
        if (!g_mems[i].used) {
            g_mems[i].used = 1;
            g_mems[i].size = (uint64_t)pages * 4096ULL;
            g_mems[i].shm_handle = shm_h;
            g_mems[i].ptr = (uint8_t *)(uintptr_t)va;
            g_mems[i].is_shm = 1;
            *out = (VkDeviceMemory)i;
            return VK_SUCCESS;
        }
    }
    (void)rbt_pal_shm_unmap((void *)(uintptr_t)va);
    (void)rbt_pal_shm_close(shm_h);
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

void vkFreeMemory(VkDevice dev, VkDeviceMemory mem, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (mem == 0 || mem >= VK_MAX_MEMS || !g_mems[mem].used) return;
    if (g_mems[mem].ptr) (void)rbt_pal_shm_unmap(g_mems[mem].ptr);
    if (g_mems[mem].shm_handle > 0) (void)rbt_pal_shm_close(g_mems[mem].shm_handle);
    g_mems[mem].used = 0;
}

VkResult vkBindBufferMemory(VkDevice dev, VkBuffer buf, VkDeviceMemory mem, VkDeviceSize off) {
    (void)dev;
    if (buf == 0 || buf >= VK_MAX_BUFS || mem == 0 || mem >= VK_MAX_MEMS) return VK_ERROR_INITIALIZATION_FAILED;
    g_bufs[buf].mem_idx = mem;
    g_bufs[buf].mem_off = off;
    return VK_SUCCESS;
}

VkResult vkBindImageMemory(VkDevice dev, VkImage img, VkDeviceMemory mem, VkDeviceSize off) {
    (void)dev;
    if (img == 0 || img >= VK_MAX_IMGS || mem == 0 || mem >= VK_MAX_MEMS) return VK_ERROR_INITIALIZATION_FAILED;
    g_imgs[img].mem_idx = mem;
    g_imgs[img].mem_off = off;
    return VK_SUCCESS;
}

VkResult vkMapMemory(VkDevice dev, VkDeviceMemory mem, VkDeviceSize off, VkDeviceSize size, VkFlags flags, void **ppData) {
    (void)dev; (void)size; (void)flags;
    if (!ppData || mem == 0 || mem >= VK_MAX_MEMS || !g_mems[mem].used) return VK_ERROR_MEMORY_MAP_FAILED;
    *ppData = g_mems[mem].ptr + off;
    return VK_SUCCESS;
}

void vkUnmapMemory(VkDevice dev, VkDeviceMemory mem) { (void)dev; (void)mem; }

VkResult vkCreateImage(VkDevice dev, const VkImageCreateInfo *ci, const VkAllocationCallbacks *a, VkImage *out) {
    (void)dev; (void)a;
    if (!ci || !out) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t i = 1; i < VK_MAX_IMGS; i++) {
        if (!g_imgs[i].used) {
            rbt_gpu_memset(&g_imgs[i], 0, sizeof(g_imgs[i]));
            g_imgs[i].used = 1;
            g_imgs[i].format = ci->format;
            g_imgs[i].width = ci->extent.width;
            g_imgs[i].height = ci->extent.height;
            g_imgs[i].usage = ci->usage;
            g_imgs[i].tex_slot = -1;
            *out = (VkImage)i;
            return VK_SUCCESS;
        }
    }
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

void vkDestroyImage(VkDevice dev, VkImage img, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (img > 0 && img < VK_MAX_IMGS) {
        if (g_imgs[img].tex_slot >= 0 && g_imgs[img].tex_slot < VK_MAX_TEX_SLOTS)
            g_tex_pool_used[g_imgs[img].tex_slot] = 0;
        g_imgs[img].used = 0;
    }
}

void vkGetImageMemoryRequirements(VkDevice dev, VkImage img, VkMemoryRequirements *req) {
    (void)dev;
    if (!req || img == 0 || img >= VK_MAX_IMGS) return;
    uint64_t bytes = (uint64_t)g_imgs[img].width * (uint64_t)g_imgs[img].height * 4ULL;
    req->size = (bytes + 4095ULL) & ~4095ULL;
    req->alignment = 4096ULL;
    req->memoryTypeBits = 1U;
}

VkResult vkCreateImageView(VkDevice dev, const VkImageViewCreateInfo *ci, const VkAllocationCallbacks *a, VkImageView *out) {
    (void)dev; (void)a;
    if (!ci || !out) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t i = 1; i < VK_MAX_VIEWS; i++) {
        if (!g_views[i].used) { g_views[i].used = 1; g_views[i].img = ci->image; *out = (VkImageView)i; return VK_SUCCESS; }
    }
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

void vkDestroyImageView(VkDevice dev, VkImageView v, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (v > 0 && v < VK_MAX_VIEWS) g_views[v].used = 0;
}

VkResult vkCreateShaderModule(VkDevice dev, const VkShaderModuleCreateInfo *ci, const VkAllocationCallbacks *a, VkShaderModule *out) {
    (void)dev; (void)a;
    if (!ci || !out || !ci->pCode || ci->codeSize < 24U || (ci->codeSize & 3U) != 0U)
        return VK_ERROR_INITIALIZATION_FAILED;
    for (uint32_t i = 1; i < VK_MAX_SHADERS; i++) {
        if (!g_shaders[i].used) {
            char err[128];
            err[0] = '\0';
            if (rbt_spirv_compile_to_tgsi(
                    ci->pCode, ci->codeSize / 4U,
                    g_shaders[i].tgsi, sizeof(g_shaders[i].tgsi),
                    &g_shaders[i].info, err, sizeof(err)) != 0) {
                return VK_ERROR_INITIALIZATION_FAILED;
            }
            g_shaders[i].used = 1;
            *out = (VkShaderModule)i;
            return VK_SUCCESS;
        }
    }
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

void vkDestroyShaderModule(VkDevice dev, VkShaderModule sm, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (sm > 0 && sm < VK_MAX_SHADERS) g_shaders[sm].used = 0;
}

VkResult vkCreateRenderPass(VkDevice dev, const VkRenderPassCreateInfo *ci, const VkAllocationCallbacks *a, VkRenderPass *out) {
    (void)dev; (void)a;
    if (!ci || !out) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t i = 1; i < VK_MAX_RPS; i++) {
        if (!g_rps[i].used) {
            rbt_gpu_memset(&g_rps[i], 0, sizeof(g_rps[i]));
            g_rps[i].used = 1;
            g_rps[i].attach_count = ci->attachmentCount;
            for (uint32_t k = 0; k < ci->attachmentCount; k++) {
                if (ci->pAttachments[k].format == VK_FORMAT_D32_SFLOAT) {
                    g_rps[i].has_depth = 1;
                    g_rps[i].depth_fmt = VK_FORMAT_D32_SFLOAT;
                } else {
                    g_rps[i].color_fmt = ci->pAttachments[k].format;
                }
            }
            *out = (VkRenderPass)i;
            return VK_SUCCESS;
        }
    }
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

void vkDestroyRenderPass(VkDevice dev, VkRenderPass rp, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (rp > 0 && rp < VK_MAX_RPS) g_rps[rp].used = 0;
}

VkResult vkCreatePipelineLayout(VkDevice dev, const VkPipelineLayoutCreateInfo *ci, const VkAllocationCallbacks *a, VkPipelineLayout *out) {
    (void)dev; (void)ci; (void)a;
    if (out) *out = 1ULL;
    return VK_SUCCESS;
}

void vkDestroyPipelineLayout(VkDevice dev, VkPipelineLayout pl, const VkAllocationCallbacks *a) {
    (void)dev; (void)pl; (void)a;
}

VkResult vkCreateGraphicsPipelines(VkDevice dev, uint64_t cache, uint32_t count, const VkGraphicsPipelineCreateInfo *cis, const VkAllocationCallbacks *a, VkPipeline *outs) {
    (void)dev; (void)cache; (void)a;
    if (!cis || !outs) return VK_ERROR_INITIALIZATION_FAILED;
    for (uint32_t n = 0; n < count; n++) {
        const VkGraphicsPipelineCreateInfo *ci = &cis[n];
        uint32_t slot = 0U;
        for (uint32_t i = 1; i < VK_MAX_PIPES; i++) {
            if (!g_pipes[i].used) { slot = i; break; }
        }
        if (slot == 0U) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
        vk_pipe_t *p = &g_pipes[slot];
        rbt_gpu_memset(p, 0, sizeof(*p));
        p->used = 1;
        for (uint32_t s = 0; s < ci->stageCount; s++) {
            if (ci->pStages[s].stage == VK_SHADER_STAGE_VERTEX_BIT) p->vs = ci->pStages[s].module;
            else if (ci->pStages[s].stage == VK_SHADER_STAGE_FRAGMENT_BIT) p->fs = ci->pStages[s].module;
        }
        p->topology = ci->pInputAssemblyState ? ci->pInputAssemblyState->topology : VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        p->cull_mode = ci->pRasterizationState ? ci->pRasterizationState->cullMode : VK_CULL_MODE_NONE;
        p->front_face = ci->pRasterizationState ? ci->pRasterizationState->frontFace : VK_FRONT_FACE_COUNTER_CLOCKWISE;
        if (ci->pDepthStencilState) {
            p->depth_test = ci->pDepthStencilState->depthTestEnable ? 1 : 0;
            p->depth_write = ci->pDepthStencilState->depthWriteEnable ? 1 : 0;
            p->depth_op = ci->pDepthStencilState->depthCompareOp;
        }
        if (ci->pVertexInputState) {
            if (ci->pVertexInputState->vertexBindingDescriptionCount > 0)
                p->vb_stride = ci->pVertexInputState->pVertexBindingDescriptions[0].stride;
            p->attr_count = ci->pVertexInputState->vertexAttributeDescriptionCount;
            if (p->attr_count > 8U) p->attr_count = 8U;
            for (uint32_t k = 0; k < p->attr_count; k++)
                p->attrs[k] = ci->pVertexInputState->pVertexAttributeDescriptions[k];
        }
        outs[n] = (VkPipeline)slot;
    }
    return VK_SUCCESS;
}

void vkDestroyPipeline(VkDevice dev, VkPipeline p, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (p > 0 && p < VK_MAX_PIPES) g_pipes[p].used = 0;
}

VkResult vkCreateFramebuffer(VkDevice dev, const VkFramebufferCreateInfo *ci, const VkAllocationCallbacks *a, VkFramebuffer *out) {
    (void)dev; (void)a;
    if (!ci || !out) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t i = 1; i < VK_MAX_FBS; i++) {
        if (!g_fbs[i].used) {
            rbt_gpu_memset(&g_fbs[i], 0, sizeof(g_fbs[i]));
            g_fbs[i].used = 1;
            g_fbs[i].width = ci->width;
            g_fbs[i].height = ci->height;
            for (uint32_t k = 0; k < ci->attachmentCount; k++) {
                VkImageView v = ci->pAttachments[k];
                if (v > 0 && v < VK_MAX_VIEWS) {
                    VkImage img = g_views[v].img;
                    if (img > 0 && img < VK_MAX_IMGS) {
                        if (g_imgs[img].format == VK_FORMAT_D32_SFLOAT) g_fbs[i].depth_img = img;
                        else g_fbs[i].color_img = img;
                    }
                }
            }
            *out = (VkFramebuffer)i;
            return VK_SUCCESS;
        }
    }
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

void vkDestroyFramebuffer(VkDevice dev, VkFramebuffer fb, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (fb > 0 && fb < VK_MAX_FBS) g_fbs[fb].used = 0;
}

VkResult vkCreateCommandPool(VkDevice dev, const VkCommandPoolCreateInfo *ci, const VkAllocationCallbacks *a, VkCommandPool *out) {
    (void)dev; (void)ci; (void)a;
    if (out) *out = 1ULL;
    return VK_SUCCESS;
}

void vkDestroyCommandPool(VkDevice dev, VkCommandPool cp, const VkAllocationCallbacks *a) {
    (void)dev; (void)cp; (void)a;
}

VkResult vkAllocateCommandBuffers(VkDevice dev, const VkCommandBufferAllocateInfo *ai, VkCommandBuffer *outs) {
    (void)dev;
    if (!ai || !outs) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t n = 0; n < ai->commandBufferCount; n++) {
        uint32_t slot = 0U;
        for (uint32_t i = 0; i < VK_MAX_CMDS; i++) {
            if (!g_cmds[i].used) { slot = i + 1U; break; }
        }
        if (slot == 0U) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
        rbt_gpu_memset(&g_cmds[slot - 1U], 0, sizeof(g_cmds[slot - 1U]));
        g_cmds[slot - 1U].used = 1;
        outs[n] = &g_cmds[slot - 1U];
    }
    return VK_SUCCESS;
}

VkResult vkBeginCommandBuffer(VkCommandBuffer cb, const VkCommandBufferBeginInfo *bi) {
    (void)bi;
    if (!cb) return VK_ERROR_INITIALIZATION_FAILED;
    cb->recording = 1;
    cb->num_draws = 0U;
    cb->has_clear = 0;
    cb->has_copy = 0;
    cb->has_b2i = 0;
    cb->cur_vbo = 0;
    cb->cur_ibo = 0;
    cb->cur_dset = 0;
    return VK_SUCCESS;
}

VkResult vkEndCommandBuffer(VkCommandBuffer cb) {
    if (!cb) return VK_ERROR_INITIALIZATION_FAILED;
    cb->recording = 0;
    return VK_SUCCESS;
}

void vkCmdBeginRenderPass(VkCommandBuffer cb, const VkRenderPassBeginInfo *bi, VkSubpassContents contents) {
    (void)contents;
    if (!cb || !bi) return;
    cb->rp = bi->renderPass;
    cb->fb = bi->framebuffer;
    cb->has_clear = 1;
    cb->clear_r = 0.0f; cb->clear_g = 0.0f; cb->clear_b = 0.0f; cb->clear_a = 1.0f;
    cb->clear_depth = 1.0f;
    if (bi->clearValueCount >= 1U && bi->pClearValues) {
        cb->clear_r = bi->pClearValues[0].color.float32[0];
        cb->clear_g = bi->pClearValues[0].color.float32[1];
        cb->clear_b = bi->pClearValues[0].color.float32[2];
        cb->clear_a = bi->pClearValues[0].color.float32[3];
    }
    if (bi->clearValueCount >= 2U && bi->pClearValues) {
        cb->clear_depth = bi->pClearValues[1].depthStencil.depth;
    }
}

void vkCmdBindPipeline(VkCommandBuffer cb, VkPipelineBindPoint bp, VkPipeline p) {
    (void)bp;
    if (cb) cb->cur_pipe = p;
}

void vkCmdSetViewport(VkCommandBuffer cb, uint32_t first, uint32_t count, const VkViewport *vps) {
    (void)first;
    if (cb && count > 0U && vps) cb->cur_vp = vps[0];
}

void vkCmdSetScissor(VkCommandBuffer cb, uint32_t first, uint32_t count, const VkRect2D *scs) {
    (void)first;
    if (cb && count > 0U && scs) cb->cur_sc = scs[0];
}

void vkCmdBindVertexBuffers(VkCommandBuffer cb, uint32_t first, uint32_t count, const VkBuffer *bufs, const VkDeviceSize *offs) {
    (void)first;
    if (cb && count > 0U && bufs) {
        cb->cur_vbo = bufs[0];
        cb->cur_vbo_off = offs ? offs[0] : 0ULL;
    }
}

void vkCmdBindIndexBuffer(VkCommandBuffer cb, VkBuffer buf, VkDeviceSize off, VkIndexType itype) {
    if (cb) { cb->cur_ibo = buf; cb->cur_ibo_off = off; cb->cur_itype = itype; }
}

void vkCmdDraw(VkCommandBuffer cb, uint32_t vcount, uint32_t icount, uint32_t firstv, uint32_t firsti) {
    if (!cb || !icount || !vcount || cb->num_draws >= VK_MAX_DRAWS) return;
    vk_draw_t *d = &cb->draws[cb->num_draws++];
    rbt_gpu_memset(d, 0, sizeof(*d));
    d->indexed = 0; d->pipe = cb->cur_pipe;
    d->vbo = cb->cur_vbo; d->vbo_off = cb->cur_vbo_off;
    d->dset = cb->cur_dset;
    d->count = vcount; d->first = firstv;
    d->instances = icount; d->first_instance = firsti;
    d->vp = cb->cur_vp; d->sc = cb->cur_sc;
}

void vkCmdDrawIndexed(VkCommandBuffer cb, uint32_t icount, uint32_t inst, uint32_t firsti, int32_t voff, uint32_t firstinst) {
    if (!cb || !inst || !icount || cb->num_draws >= VK_MAX_DRAWS) return;
    vk_draw_t *d = &cb->draws[cb->num_draws++];
    rbt_gpu_memset(d, 0, sizeof(*d));
    d->indexed = 1; d->pipe = cb->cur_pipe;
    d->vbo = cb->cur_vbo; d->vbo_off = cb->cur_vbo_off;
    d->ibo = cb->cur_ibo; d->ibo_off = cb->cur_ibo_off;
    d->index_type = cb->cur_itype;
    d->dset = cb->cur_dset;
    d->count = icount; d->first = firsti;
    d->instances = inst; d->first_instance = firstinst; d->bias = voff;
    d->vp = cb->cur_vp; d->sc = cb->cur_sc;
}

void vkCmdCopyImageToBuffer(VkCommandBuffer cb, VkImage src, VkImageLayout layout, VkBuffer dst, uint32_t rcount, const VkBufferImageCopy *regs) {
    (void)layout;
    if (!cb || rcount == 0U || !regs) return;
    cb->has_copy = 1;
    cb->copy_src = src;
    cb->copy_dst = dst;
    cb->copy_off = regs[0].bufferOffset;
}

void vkCmdCopyBufferToImage(VkCommandBuffer cb, VkBuffer src, VkImage dst, VkImageLayout layout, uint32_t rcount, const VkBufferImageCopy *regs) {
    (void)layout;
    if (!cb || rcount == 0U || !regs) return;
    cb->has_b2i = 1;
    cb->b2i_src = src;
    cb->b2i_dst = dst;
    cb->b2i_off = regs[0].bufferOffset;
    cb->b2i_w = regs[0].imageExtent.width;
    cb->b2i_h = regs[0].imageExtent.height;
}

void vkCmdPipelineBarrier(VkCommandBuffer cb, VkPipelineStageFlags s, VkPipelineStageFlags d, VkDependencyFlags f, uint32_t mbc, const void *mb, uint32_t bmbc, const void *bmb, uint32_t imbc, const VkImageMemoryBarrier *imb) {
    (void)cb; (void)s; (void)d; (void)f; (void)mbc; (void)mb; (void)bmbc; (void)bmb; (void)imbc; (void)imb;
}

void vkCmdBindDescriptorSets(VkCommandBuffer cb, VkPipelineBindPoint bp, VkPipelineLayout pl, uint32_t firstSet, uint32_t count, const VkDescriptorSet *sets, uint32_t doffCnt, const uint32_t *doffs) {
    (void)bp; (void)pl; (void)firstSet; (void)doffCnt; (void)doffs;
    if (cb && count > 0U && sets) cb->cur_dset = sets[0];
}

VkResult vkCreateSampler(VkDevice dev, const VkSamplerCreateInfo *ci, const VkAllocationCallbacks *a, VkSampler *out) {
    (void)dev; (void)a;
    if (!out) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t i = 1; i < VK_MAX_SAMPLERS; i++) {
        if (!g_samplers[i].used) {
            g_samplers[i].used = 1;
            g_samplers[i].min_linear = ci && ci->minFilter == VK_FILTER_LINEAR;
            g_samplers[i].mag_linear = ci && ci->magFilter == VK_FILTER_LINEAR;
            g_samplers[i].clamp_s = ci && ci->addressModeU == VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
            g_samplers[i].clamp_t = ci && ci->addressModeV == VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
            *out = (VkSampler)i;
            return VK_SUCCESS;
        }
    }
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

void vkDestroySampler(VkDevice dev, VkSampler s, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (s > 0 && s < VK_MAX_SAMPLERS) g_samplers[s].used = 0;
}

VkResult vkCreateDescriptorSetLayout(VkDevice dev, const VkDescriptorSetLayoutCreateInfo *ci, const VkAllocationCallbacks *a, VkDescriptorSetLayout *out) {
    (void)dev; (void)ci; (void)a;
    if (out) *out = 1ULL;
    return VK_SUCCESS;
}

void vkDestroyDescriptorSetLayout(VkDevice dev, VkDescriptorSetLayout l, const VkAllocationCallbacks *a) {
    (void)dev; (void)l; (void)a;
}

VkResult vkCreateDescriptorPool(VkDevice dev, const VkDescriptorPoolCreateInfo *ci, const VkAllocationCallbacks *a, VkDescriptorPool *out) {
    (void)dev; (void)ci; (void)a;
    if (out) *out = 1ULL;
    return VK_SUCCESS;
}

void vkDestroyDescriptorPool(VkDevice dev, VkDescriptorPool p, const VkAllocationCallbacks *a) {
    (void)dev; (void)p; (void)a;
}

VkResult vkAllocateDescriptorSets(VkDevice dev, const VkDescriptorSetAllocateInfo *ai, VkDescriptorSet *outs) {
    (void)dev;
    if (!ai || !outs) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t n = 0; n < ai->descriptorSetCount; n++) {
        uint32_t slot = 0U;
        for (uint32_t i = 1; i < VK_MAX_DSETS; i++) {
            if (!g_dsets[i].used) { slot = i; break; }
        }
        if (slot == 0U) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
        rbt_gpu_memset(&g_dsets[slot], 0, sizeof(g_dsets[slot]));
        g_dsets[slot].used = 1;
        outs[n] = (VkDescriptorSet)slot;
    }
    return VK_SUCCESS;
}

void vkUpdateDescriptorSets(VkDevice dev, uint32_t wc, const VkWriteDescriptorSet *writes, uint32_t cc, const void *copies) {
    (void)dev; (void)cc; (void)copies;
    if (!writes) return;
    for (uint32_t i = 0; i < wc; i++) {
        const VkWriteDescriptorSet *w = &writes[i];
        if (w->dstSet == 0 || w->dstSet >= VK_MAX_DSETS) continue;
        vk_dset_t *ds = &g_dsets[w->dstSet];
        if (w->descriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER && w->pBufferInfo) {
            ds->ubo_buf = w->pBufferInfo->buffer;
            ds->ubo_off = w->pBufferInfo->offset;
            ds->ubo_range = w->pBufferInfo->range;
        } else if (w->descriptorType == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER && w->pImageInfo) {
            ds->sampler = w->pImageInfo->sampler;
            if (w->pImageInfo->imageView > 0 && w->pImageInfo->imageView < VK_MAX_VIEWS) {
                ds->tex_img = g_views[w->pImageInfo->imageView].img;
            }
        }
    }
}

void vkCmdEndRenderPass(VkCommandBuffer cb) { (void)cb; }

VkResult vkQueueSubmit(VkQueue q, uint32_t scount, const VkSubmitInfo *subs, VkFence fence) {
    (void)q;
    if (!subs || scount == 0U) return VK_SUCCESS;
    for (uint32_t s = 0; s < scount; s++) {
        for (uint32_t c = 0; c < subs[s].commandBufferCount; c++) {
            VkCommandBuffer cb = subs[s].pCommandBuffers[c];
            if (!cb) return VK_ERROR_INITIALIZATION_FAILED;
            if (cb->has_b2i && cb->b2i_src > 0 && cb->b2i_src < VK_MAX_BUFS &&
                cb->b2i_dst > 0 && cb->b2i_dst < VK_MAX_IMGS) {
                uint64_t smi = g_bufs[cb->b2i_src].mem_idx;
                uint32_t bytes = cb->b2i_w * cb->b2i_h * 4U;
                if (smi > 0 && smi < VK_MAX_MEMS && bytes <= VK_MAX_TEX_BYTES) {
                    int slot = g_imgs[cb->b2i_dst].tex_slot;
                    if (slot < 0) {
                        for (int ts = 0; ts < VK_MAX_TEX_SLOTS; ts++) {
                            if (!g_tex_pool_used[ts]) { g_tex_pool_used[ts] = 1; slot = ts; break; }
                        }
                    }
                    if (slot >= 0) {
                        rbt_gpu_memcpy(g_tex_pool[slot],
                                       g_mems[smi].ptr + g_bufs[cb->b2i_src].mem_off + cb->b2i_off,
                                       bytes);
                        g_imgs[cb->b2i_dst].tex_slot = slot;
                        g_imgs[cb->b2i_dst].tex_bytes = bytes;
                    }
                }
            }
            if (cb->num_draws == 0U && !cb->has_copy) continue;
            if (cb->fb == 0 || cb->fb >= VK_MAX_FBS) return VK_ERROR_INITIALIZATION_FAILED;
            vk_fb_t *fb = &g_fbs[cb->fb];
            uint32_t w = fb->width, h = fb->height;
            uint32_t color_bytes = w * h * 4U;

            /* Find destination readback Shm/1 handle (or fallback to any allocated mem) */
            int64_t rb_shm = 0;
            uint64_t rb_off = 0ULL;
            if (cb->has_copy && cb->copy_dst > 0 && cb->copy_dst < VK_MAX_BUFS) {
                uint64_t mi = g_bufs[cb->copy_dst].mem_idx;
                if (mi > 0 && mi < VK_MAX_MEMS) {
                    rb_shm = g_mems[mi].shm_handle;
                    rb_off = g_bufs[cb->copy_dst].mem_off + cb->copy_off;
                }
            }
            if (rb_shm <= 0) {
                /* Allocate temporary Shm if caller didn't supply copyImageToBuffer */
                return VK_ERROR_INITIALIZATION_FAILED;
            }

            rbt_pal_gpu_res_t res[16];
            uint32_t nres = 0U;
            res[nres++] = (rbt_pal_gpu_res_t){
                1, RBT_RENDER_TARGET_TEX2D, RBT_RENDER_FMT_BGRA8_UNORM,
                RBT_RENDER_BIND_RENDER_TARGET | RBT_RENDER_BIND_SCANOUT,
                (int32_t)w, (int32_t)h, (int32_t)color_bytes, 0, 0
            };
            res[nres++] = (rbt_pal_gpu_res_t){
                2, RBT_RENDER_TARGET_TEX2D, RBT_RENDER_FMT_DEPTH32F,
                RBT_RENDER_BIND_DEPTH_STENCIL,
                (int32_t)w, (int32_t)h, (int32_t)color_bytes, 0, 0
            };

            /* Upload staging inside the same readback Shm? Better: use a small dedicated staging offset if space exists,
             * OR upload vertices inline via RESOURCE_INLINE_WRITE and indices via Shm!
             * Here we place any index buffer upload right after the readback image in the same Shm when room allows. */
            uint64_t mi_rb = g_bufs[cb->copy_dst].mem_idx;
            uint64_t rb_shm_size = g_mems[mi_rb].size;
            uint8_t *rb_shm_ptr = g_mems[mi_rb].ptr;
            uint32_t upload_start = (uint32_t)(rb_off + color_bytes);
            uint32_t upload_cur = upload_start;

            uint32_t buf_res[VK_MAX_BUFS];
            uint32_t img_res[VK_MAX_IMGS];
            rbt_gpu_memset(buf_res, 0, sizeof(buf_res));
            rbt_gpu_memset(img_res, 0, sizeof(img_res));
            uint32_t next_res = 3U;

            for (uint32_t di = 0; di < cb->num_draws; di++) {
                vk_draw_t *dr = &cb->draws[di];
                if (dr->vbo > 0 && dr->vbo < VK_MAX_BUFS && buf_res[dr->vbo] == 0U && nres < 16U) {
                    uint32_t sz = (uint32_t)g_bufs[dr->vbo].size;
                    buf_res[dr->vbo] = next_res++;
                    res[nres++] = (rbt_pal_gpu_res_t){
                        (int32_t)buf_res[dr->vbo], RBT_RENDER_TARGET_BUFFER, RBT_RENDER_FMT_R8_UNORM,
                        RBT_RENDER_BIND_VERTEX_BUFFER, (int32_t)sz, 1, (int32_t)sz, 0, 0
                    };
                }
                if (dr->dset > 0 && dr->dset < VK_MAX_DSETS) {
                    VkImage timg = g_dsets[dr->dset].tex_img;
                    if (timg > 0 && timg < VK_MAX_IMGS && g_imgs[timg].tex_slot >= 0 && img_res[timg] == 0U && nres < 16U) {
                        uint32_t sz = g_imgs[timg].tex_bytes;
                        if ((uint64_t)upload_cur + sz <= rb_shm_size) {
                            img_res[timg] = next_res++;
                            rbt_gpu_memcpy(rb_shm_ptr + upload_cur, g_tex_pool[g_imgs[timg].tex_slot], sz);
                            res[nres++] = (rbt_pal_gpu_res_t){
                                (int32_t)img_res[timg], RBT_RENDER_TARGET_TEX2D, RBT_RENDER_FMT_RGBA8_UNORM,
                                RBT_RENDER_BIND_SAMPLER_VIEW,
                                (int32_t)g_imgs[timg].width, (int32_t)g_imgs[timg].height, (int32_t)sz,
                                (int32_t)(upload_cur - upload_start), (int32_t)sz
                            };
                            upload_cur += (sz + 15U) & ~15U;
                        }
                    }
                }
            if (dr->indexed && dr->ibo > 0 && dr->ibo < VK_MAX_BUFS && buf_res[dr->ibo] == 0U && nres < 16U) {
                uint32_t sz = (uint32_t)g_bufs[dr->ibo].size;
                uint64_t imi = g_bufs[dr->ibo].mem_idx;
                if (imi > 0 && imi < VK_MAX_MEMS) {
                    buf_res[dr->ibo] = next_res++;
                    if ((uint64_t)upload_cur + sz <= rb_shm_size) {
                        rbt_gpu_memcpy(rb_shm_ptr + upload_cur, g_mems[imi].ptr + g_bufs[dr->ibo].mem_off, sz);
                        res[nres++] = (rbt_pal_gpu_res_t){
                            (int32_t)buf_res[dr->ibo], RBT_RENDER_TARGET_BUFFER, RBT_RENDER_FMT_R8_UNORM,
                            RBT_RENDER_BIND_INDEX_BUFFER, (int32_t)sz, 1, (int32_t)sz,
                            (int32_t)(upload_cur - upload_start), (int32_t)sz
                        };
                        upload_cur += (sz + 15U) & ~15U;
                    } else {
                        res[nres++] = (rbt_pal_gpu_res_t){
                            (int32_t)buf_res[dr->ibo], RBT_RENDER_TARGET_BUFFER, RBT_RENDER_FMT_R8_UNORM,
                            RBT_RENDER_BIND_INDEX_BUFFER, (int32_t)sz, 1, (int32_t)sz, 0, 0
                        };
                    }
                }
            }
            }

            rbt_vbuf_t vb = { g_vk_stream, RBT_VIRGL_MAX_WORDS, 0U, 0 };
            uint32_t next_obj = 1U;
            uint32_t csurf = next_obj++;
            uint32_t zsurf = next_obj++;
            rbt_vb_create_surface(&vb, csurf, 1U, RBT_VIRGL_FMT_B8G8R8A8_UNORM);
            rbt_vb_create_surface(&vb, zsurf, 2U, RBT_VIRGL_FMT_Z32_FLOAT);
            rbt_vb_set_fb(&vb, zsurf, csurf);

            uint32_t blend_h = next_obj++;
            rbt_vb_blend_opaque(&vb, blend_h);

            uint32_t init_dsa = next_obj++;
            rbt_vb_dsa(&vb, init_dsa, 1, 1, 1U);
            uint32_t init_rast = next_obj++;
            rbt_vb_rasterizer(&vb, init_rast, 0, 1, 1);
            rbt_vb_viewport(&vb, 0.0f, 0.0f, (float)w, (float)h, 0.0f, 1.0f, 1);
            rbt_vb_scissor(&vb, 0U, 0U, w, h);
            rbt_vb_clear(&vb, RBT_PIPE_CLEAR_COLOR0 | RBT_PIPE_CLEAR_DEPTH,
                         cb->clear_r, cb->clear_g, cb->clear_b, cb->clear_a, (double)cb->clear_depth);

            int vbo_up[VK_MAX_BUFS];
            rbt_gpu_memset(vbo_up, 0, sizeof(vbo_up));
            int ibo_up[VK_MAX_BUFS];
            rbt_gpu_memset(ibo_up, 0, sizeof(ibo_up));
            for (uint32_t di = 0; di < cb->num_draws; di++) {
                vk_draw_t *dr = &cb->draws[di];
                if (dr->vbo > 0 && dr->vbo < VK_MAX_BUFS && buf_res[dr->vbo] && !vbo_up[dr->vbo]) {
                    uint64_t vmi = g_bufs[dr->vbo].mem_idx;
                    if (vmi > 0 && vmi < VK_MAX_MEMS) {
                        rbt_vb_inline_write_buf(&vb, buf_res[dr->vbo],
                                                g_mems[vmi].ptr + g_bufs[dr->vbo].mem_off,
                                                (uint32_t)g_bufs[dr->vbo].size);
                        vbo_up[dr->vbo] = 1;
                    }
                }
                if (dr->indexed && dr->ibo > 0 && dr->ibo < VK_MAX_BUFS && buf_res[dr->ibo] && !ibo_up[dr->ibo]) {
                    int uploaded_via_shm = 0;
                    for (uint32_t ri = 0; ri < nres; ri++) {
                        if ((uint32_t)res[ri].client_res_id == buf_res[dr->ibo] && res[ri].upload_bytes > 0)
                            uploaded_via_shm = 1;
                    }
                    if (!uploaded_via_shm) {
                        uint64_t imi = g_bufs[dr->ibo].mem_idx;
                        if (imi > 0 && imi < VK_MAX_MEMS) {
                            rbt_vb_inline_write_buf(&vb, buf_res[dr->ibo],
                                                    g_mems[imi].ptr + g_bufs[dr->ibo].mem_off,
                                                    (uint32_t)g_bufs[dr->ibo].size);
                            ibo_up[dr->ibo] = 1;
                        }
                    }
                }
            }

            uint32_t pipe_vs[VK_MAX_PIPES];
            uint32_t pipe_fs[VK_MAX_PIPES];
            rbt_gpu_memset(pipe_vs, 0, sizeof(pipe_vs));
            rbt_gpu_memset(pipe_fs, 0, sizeof(pipe_fs));

            for (uint32_t di = 0; di < cb->num_draws; di++) {
                vk_draw_t *dr = &cb->draws[di];
                if (dr->pipe == 0 || dr->pipe >= VK_MAX_PIPES) continue;
                vk_pipe_t *p = &g_pipes[dr->pipe];
                uint32_t dsa_h = next_obj++;
                rbt_vb_dsa(&vb, dsa_h, p->depth_test, p->depth_write, vk_to_pipe_func(p->depth_op));
                uint32_t rast_h = next_obj++;
                rbt_vb_rasterizer(&vb, rast_h, p->cull_mode, p->front_face == VK_FRONT_FACE_COUNTER_CLOCKWISE, 1);
                if (dr->vp.width > 0.0f && dr->vp.height > 0.0f) {
                    rbt_vb_viewport(&vb, dr->vp.x, dr->vp.y, dr->vp.width, dr->vp.height,
                                    dr->vp.minDepth, dr->vp.maxDepth, 1);
                }
                if (dr->sc.extent.width > 0U && dr->sc.extent.height > 0U) {
                    rbt_vb_scissor(&vb, (uint32_t)dr->sc.offset.x, (uint32_t)dr->sc.offset.y,
                                   (uint32_t)(dr->sc.offset.x + (int32_t)dr->sc.extent.width),
                                   (uint32_t)(dr->sc.offset.y + (int32_t)dr->sc.extent.height));
                }
                if (pipe_vs[dr->pipe] == 0U && p->vs > 0 && p->fs > 0) {
                    pipe_vs[dr->pipe] = next_obj++;
                    pipe_fs[dr->pipe] = next_obj++;
                    rbt_vb_shader_tgsi(&vb, pipe_vs[dr->pipe], 0U, g_shaders[p->vs].tgsi);
                    rbt_vb_shader_tgsi(&vb, pipe_fs[dr->pipe], 1U, g_shaders[p->fs].tgsi);
                } else if (di > 0 && cb->draws[di-1].pipe != dr->pipe) {
                    rbt_vb_bind_shader(&vb, pipe_vs[dr->pipe], 0U);
                    rbt_vb_bind_shader(&vb, pipe_fs[dr->pipe], 1U);
                }
                if (dr->dset > 0 && dr->dset < VK_MAX_DSETS) {
                    vk_dset_t *ds = &g_dsets[dr->dset];
                    if (ds->ubo_buf > 0 && ds->ubo_buf < VK_MAX_BUFS) {
                        uint64_t umi = g_bufs[ds->ubo_buf].mem_idx;
                        uint64_t range = ds->ubo_range ? ds->ubo_range : g_bufs[ds->ubo_buf].size;
                        if (umi > 0 && umi < VK_MAX_MEMS && range >= 4ULL) {
                            const float *fp = (const float *)(const void *)(g_mems[umi].ptr + g_bufs[ds->ubo_buf].mem_off + ds->ubo_off);
                            rbt_vb_constbuf(&vb, 0U, fp, (uint32_t)(range / 4ULL));
                        }
                    }
                    if (ds->tex_img > 0 && ds->tex_img < VK_MAX_IMGS && img_res[ds->tex_img]) {
                        uint32_t sv_h = next_obj++;
                        uint32_t ss_h = next_obj++;
                        if (!ds->sampler || ds->sampler >= VK_MAX_SAMPLERS || !g_samplers[ds->sampler].used)
                            return VK_ERROR_INITIALIZATION_FAILED;
                        const vk_sampler_t *samp = &g_samplers[ds->sampler];
                        rbt_vb_sampler_view_2d(&vb, sv_h, img_res[ds->tex_img], RBT_VIRGL_FMT_R8G8B8A8_UNORM);
                        rbt_vb_sampler_state(&vb, ss_h, samp->min_linear, samp->mag_linear, samp->clamp_s, samp->clamp_t);
                        rbt_vb_set_sampler_views(&vb, 1U, 0U, 1U, &sv_h);
                        rbt_vb_bind_sampler_states(&vb, 1U, 0U, 1U, &ss_h);
                    }
                }
                if (p->attr_count > 0U && buf_res[dr->vbo]) {
                    uint32_t ve_h = next_obj++;
                    rbt_vb_create_obj(&vb, RBT_VIRGL_OBJ_VERTEX_ELEMENTS, 1U + p->attr_count * 4U);
                    rbt_vb_emit(&vb, ve_h);
                    for (uint32_t k = 0; k < p->attr_count; k++) {
                        rbt_vb_emit(&vb, p->attrs[k].offset);
                        rbt_vb_emit(&vb, 0U);
                        rbt_vb_emit(&vb, 0U);
                        rbt_vb_emit(&vb, vk_fmt_virgl(p->attrs[k].format));
                    }
                    rbt_vb_bind_obj(&vb, RBT_VIRGL_OBJ_VERTEX_ELEMENTS, ve_h);
                    rbt_vb_pkt(&vb, RBT_VIRGL_CCMD_SET_VERTEX_BUFFERS, 0U, 3U);
                    rbt_vb_emit(&vb, p->vb_stride);
                    rbt_vb_emit(&vb, (uint32_t)dr->vbo_off);
                    rbt_vb_emit(&vb, buf_res[dr->vbo]);
                }
                if (dr->indexed) {
                    uint32_t isz = (dr->index_type == VK_INDEX_TYPE_UINT32) ? 4U : 2U;
                    if (dr->ibo >= VK_MAX_BUFS || rbt_vb_index_buffer(&vb, buf_res[dr->ibo], g_bufs[dr->ibo].size,
                                                                       isz, dr->ibo_off, dr->first, dr->count) != 0)
                        return VK_ERROR_INITIALIZATION_FAILED;
                }
                rbt_vb_draw_vbo(&vb, dr->indexed ? 0U : dr->first, dr->count, vk_to_pipe_prim(p->topology),
                                dr->indexed, dr->instances, dr->bias, dr->first_instance);
            }

            if (vb.overflow) return VK_ERROR_OUT_OF_DEVICE_MEMORY;

            int rc = rbt_pal_gpu_submit3d(
                RBT_PAL_GPU_CAP_DEFAULT,
                res, nres,
                g_vk_stream, vb.len,
                rb_shm,
                (uint64_t)upload_start, upload_cur - upload_start,
                0, rb_off, color_bytes);
            if (rc != 0) return VK_ERROR_DEVICE_LOST;
        }
    }
    if (fence > 0 && fence < VK_MAX_FENCES) g_fences[fence] = 1;
    return VK_SUCCESS;
}

VkResult vkQueueWaitIdle(VkQueue q) { (void)q; return VK_SUCCESS; }

VkResult vkCreateFence(VkDevice dev, const VkFenceCreateInfo *ci, const VkAllocationCallbacks *a, VkFence *out) {
    (void)dev; (void)a;
    if (!out) return VK_ERROR_OUT_OF_HOST_MEMORY;
    for (uint32_t i = 1; i < VK_MAX_FENCES; i++) {
        g_fences[i] = (ci && (ci->flags & VK_FENCE_CREATE_SIGNALED_BIT)) ? 1 : 0;
        *out = (VkFence)i;
        return VK_SUCCESS;
    }
    return VK_ERROR_OUT_OF_DEVICE_MEMORY;
}

VkResult vkWaitForFences(VkDevice dev, uint32_t count, const VkFence *fences, VkBool32 waitAll, uint64_t timeout) {
    (void)dev; (void)waitAll; (void)timeout;
    if (!fences) return VK_SUCCESS;
    for (uint32_t i = 0; i < count; i++) {
        if (fences[i] > 0 && fences[i] < VK_MAX_FENCES && !g_fences[fences[i]]) return VK_TIMEOUT;
    }
    return VK_SUCCESS;
}

VkResult vkResetFences(VkDevice dev, uint32_t count, const VkFence *fences) {
    (void)dev;
    if (!fences) return VK_SUCCESS;
    for (uint32_t i = 0; i < count; i++) {
        if (fences[i] > 0 && fences[i] < VK_MAX_FENCES) g_fences[fences[i]] = 0;
    }
    return VK_SUCCESS;
}

void vkDestroyFence(VkDevice dev, VkFence fence, const VkAllocationCallbacks *a) {
    (void)dev; (void)a;
    if (fence > 0 && fence < VK_MAX_FENCES) g_fences[fence] = 0;
}
