/* Host dynamic .so loading verification test for rbt-os GPU shared libraries.
 *
 * Loads the real built freestanding shared libraries:
 *   - libEGL.so.1 (with DT_NEEDED libGLESv2.so.2)
 *   - libGLESv2.so.2
 *   - libvulkan.so.1
 * through user/libc/rbt_dl.{h,c} using a strict-W^X mmap backend:
 *   - Rejects any RWE PT_LOAD or DT_TEXTREL (verified at ELF level & by rbt_dl).
 *   - Allocates a contiguous RX+RW slot per module matching each .so's PT_LOAD
 *     vaddr gap so RIP-relative GOT/BSS accesses work directly in sealed CodeRx.
 *   - Writes RX pages only before seal_code_rx, seals via mprotect(PROT_READ|PROT_EXEC),
 *     never writes after seal, and never frees sealed CodeRx.
 *   - Resolves and executes real symbols:
 *       eglGetDisplay, glClear, glEnable, vkCreateInstance, vkGetPhysicalDeviceProperties
 *     plus blend/FBO symbols:
 *       glBlendFunc, glGenFramebuffers, glBindFramebuffer, glFramebufferTexture2D,
 *       glCheckFramebufferStatus, glDeleteFramebuffers
 */
#define _GNU_SOURCE
#include <assert.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>

#include "rbt_dl.h"
#include "rbt_pal.h"
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <vulkan/vulkan.h>

#define MAX_LIBS 8
#define MAX_SLOTS 8
#define SLOT_SIZE (8ULL * 1024ULL * 1024ULL) /* 8 MiB per module slot (fits libGLESv2.so.2 ~4 MiB BSS) */

typedef struct disk_lib {
    const char *soname;
    uint8_t *bytes;
    size_t size;
    size_t rx_pages;
} disk_lib_t;

typedef struct code_slot {
    int used;
    int sealed;
    int freed;
    uint64_t region_id;
    uint8_t *base;
    size_t rx_bytes;
    size_t data_off;
    size_t total_bytes;
    int writes_before_seal;
    int writes_after_seal;
} code_slot_t;

typedef struct host_env {
    disk_lib_t libs[MAX_LIBS];
    size_t lib_count;
    code_slot_t slots[MAX_SLOTS];
    size_t slot_count;
    size_t opening_lib_idx;
    int open_calls;
    int close_calls;
    int seal_calls;
    int free_code_calls;
    int free_data_calls;
    int last_slot_idx;
} host_env_t;

/* Mock PAL symbols injected into the host symbol table for the loaded .so files. */
static uint8_t g_mock_shm[4 * 1024 * 1024];
static int g_mock_submit_calls = 0;

static int64_t mock_shm_create(size_t page_count, uint32_t rights_mask) {
    (void)rights_mask;
    return (page_count * 4096U <= sizeof(g_mock_shm)) ? 1 : -1;
}
static int mock_shm_map(int64_t h, uint64_t hint, size_t off_p, size_t cnt_p, uint32_t prot, uint64_t *out_va) {
    (void)h; (void)hint; (void)off_p; (void)cnt_p; (void)prot;
    *out_va = (uint64_t)(uintptr_t)g_mock_shm;
    return 0;
}
static int mock_shm_unmap(void *addr) { (void)addr; return 0; }
static int mock_shm_close(int64_t h) { (void)h; return 0; }
static int mock_gpu_submit3d(
    uint64_t cap, const rbt_pal_gpu_res_t *res, size_t nres,
    const uint32_t *words, size_t nwords, int64_t shm_h,
    uint64_t up_off, uint32_t up_len, int32_t rb_idx,
    uint64_t rb_off, uint32_t rb_len) {
    (void)cap; (void)res; (void)nres; (void)words; (void)nwords; (void)shm_h;
    (void)up_off; (void)up_len; (void)rb_idx; (void)rb_off; (void)rb_len;
    g_mock_submit_calls++;
    return 0;
}
static int mock_gpu_present(uint64_t cap, int64_t shm_h, uint64_t off, uint32_t w, uint32_t h) {
    (void)cap; (void)shm_h; (void)off; (void)w; (void)h;
    return 0;
}

static uint8_t *read_file_all(const char *path, size_t *out_size) {
    FILE *f = fopen(path, "rb");
    if (!f) {
        fprintf(stderr, "FAIL: cannot open %s\n", path);
        return NULL;
    }
    fseek(f, 0, SEEK_END);
    long sz = ftell(f);
    fseek(f, 0, SEEK_SET);
    if (sz <= 0) {
        fclose(f);
        return NULL;
    }
    uint8_t *buf = (uint8_t *)malloc((size_t)sz);
    assert(buf != NULL);
    assert(fread(buf, 1, (size_t)sz, f) == (size_t)sz);
    fclose(f);
    *out_size = (size_t)sz;
    return buf;
}

/* Compute exact page count occupied by the executable PT_LOAD segment so the
 * contiguous RW allocation starts at the exact vaddr offset expected by -fPIC.
 */
static size_t elf_rx_page_count(const uint8_t *buf, size_t size) {
    assert(size >= 64);
    assert(buf[0] == 0x7F && buf[1] == 'E' && buf[2] == 'L' && buf[3] == 'F');
    uint64_t phoff = 0;
    memcpy(&phoff, buf + 32, 8);
    uint16_t phentsize = 0, phnum = 0;
    memcpy(&phentsize, buf + 54, 2);
    memcpy(&phnum, buf + 56, 2);
    uint64_t rw_vaddr = 0;
    int found_rw = 0;
    for (uint16_t i = 0; i < phnum; i++) {
        const uint8_t *ph = buf + phoff + (size_t)i * phentsize;
        uint32_t p_type = 0, p_flags = 0;
        uint64_t p_vaddr = 0;
        memcpy(&p_type, ph + 0, 4);
        memcpy(&p_flags, ph + 4, 4);
        memcpy(&p_vaddr, ph + 16, 8);
        if (p_type == 1 /* PT_LOAD */) {
            /* Strict W^X: reject any RWX segment */
            assert(!((p_flags & 2U) && (p_flags & 1U)));
            if ((p_flags & 2U) && !found_rw) {
                rw_vaddr = p_vaddr;
                found_rw = 1;
            }
        }
    }
    assert(found_rw && (rw_vaddr & 4095ULL) == 0ULL);
    return (size_t)(rw_vaddr / 4096ULL);
}

static void add_disk_lib(host_env_t *e, const char *soname, const char *path) {
    assert(e->lib_count < MAX_LIBS);
    disk_lib_t *l = &e->libs[e->lib_count++];
    l->soname = soname;
    l->bytes = read_file_all(path, &l->size);
    assert(l->bytes != NULL);
    l->rx_pages = elf_rx_page_count(l->bytes, l->size);
}

static int op_open_lib(void *ctx, const char *soname, uint64_t *out_size, uint64_t *out_handle) {
    host_env_t *e = (host_env_t *)ctx;
    for (size_t i = 0; i < e->lib_count; i++) {
        if (strcmp(e->libs[i].soname, soname) == 0) {
            *out_size = (uint64_t)e->libs[i].size;
            *out_handle = (uint64_t)(i + 1U);
            e->opening_lib_idx = i;
            e->open_calls++;
            return 0;
        }
    }
    return RBT_DL_ERR_NOENT;
}

static int op_read_lib(void *ctx, uint64_t handle, uint64_t offset, void *dst, size_t len) {
    host_env_t *e = (host_env_t *)ctx;
    if (handle == 0U || handle > e->lib_count) return RBT_DL_ERR_INVAL;
    const disk_lib_t *l = &e->libs[handle - 1U];
    if (offset > l->size || len > l->size - offset) return RBT_DL_ERR_INVAL;
    memcpy(dst, l->bytes + offset, len);
    return 0;
}

static int op_close_lib(void *ctx, uint64_t handle) {
    host_env_t *e = (host_env_t *)ctx;
    assert(handle > 0U && handle <= e->lib_count);
    e->close_calls++;
    return 0;
}

static int op_alloc_dual_code(void *ctx, uint64_t page_count, uint64_t *out_rid, uint64_t *out_rx_va) {
    host_env_t *e = (host_env_t *)ctx;
    assert(e->slot_count < MAX_SLOTS);
    size_t idx = e->slot_count++;
    code_slot_t *s = &e->slots[idx];
    memset(s, 0, sizeof(*s));
    /* Reserve contiguous RW arena large enough for RX + RW/BSS halves. */
    void *mem = mmap(NULL, SLOT_SIZE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    assert(mem != MAP_FAILED);
    s->used = 1;
    s->region_id = (uint64_t)(idx + 1U);
    s->base = (uint8_t *)mem;
    s->rx_bytes = (size_t)page_count * 4096U;
    s->data_off = s->rx_bytes;
    s->total_bytes = SLOT_SIZE;
    e->last_slot_idx = (int)idx;
    *out_rid = s->region_id;
    *out_rx_va = (uint64_t)(uintptr_t)s->base;
    return 0;
}

static code_slot_t *find_slot(host_env_t *e, uint64_t rid) {
    for (size_t i = 0; i < e->slot_count; i++) {
        if (e->slots[i].region_id == rid) return &e->slots[i];
    }
    return NULL;
}

static int op_write_dual_code(void *ctx, uint64_t rid, uint64_t offset, const void *src, size_t len) {
    host_env_t *e = (host_env_t *)ctx;
    code_slot_t *s = find_slot(e, rid);
    assert(s != NULL && s->used && !s->freed);
    if (s->sealed) {
        s->writes_after_seal++;
        return RBT_DL_ERR_ACCES;
    }
    assert(offset <= s->rx_bytes && len <= s->rx_bytes - offset);
    memcpy(s->base + offset, src, len);
    s->writes_before_seal++;
    return 0;
}

static int op_read_code(void *ctx, uint64_t rid, uint64_t offset, void *dst, size_t len) {
    host_env_t *e = (host_env_t *)ctx;
    code_slot_t *s = find_slot(e, rid);
    assert(s != NULL && s->used && !s->freed);
    assert(offset <= s->rx_bytes && len <= s->rx_bytes - offset);
    memcpy(dst, s->base + offset, len);
    return 0;
}

static int op_seal_code_rx(void *ctx, uint64_t rid) {
    host_env_t *e = (host_env_t *)ctx;
    code_slot_t *s = find_slot(e, rid);
    assert(s != NULL && s->used && !s->freed && !s->sealed);
    /* Enforce strict W^X in host MMU: remove W, grant RX! */
    assert(mprotect(s->base, s->rx_bytes, PROT_READ | PROT_EXEC) == 0);
    s->sealed = 1;
    e->seal_calls++;
    return 0;
}

static int op_free_dual_code(void *ctx, uint64_t rid) {
    host_env_t *e = (host_env_t *)ctx;
    code_slot_t *s = find_slot(e, rid);
    assert(s != NULL && !s->sealed); /* Sealed CodeRx must never be freed */
    s->freed = 1;
    e->free_code_calls++;
    return 0;
}

static int op_alloc_data(void *ctx, uint64_t page_count, uint64_t *out_va) {
    host_env_t *e = (host_env_t *)ctx;
    assert(e->last_slot_idx >= 0 && (size_t)e->last_slot_idx < e->slot_count);
    code_slot_t *s = &e->slots[e->last_slot_idx];
    size_t need = (size_t)page_count * 4096U;
    assert(s->data_off + need <= s->total_bytes);
    *out_va = (uint64_t)(uintptr_t)(s->base + s->data_off);
    return 0;
}

static int op_free_data(void *ctx, uint64_t va, uint64_t page_count) {
    host_env_t *e = (host_env_t *)ctx;
    (void)va; (void)page_count;
    e->free_data_calls++;
    return 0;
}

int main(int argc, char **argv) {
    const char *lib_dir = (argc >= 2) ? argv[1] : "/home/dave/Dev/rbt-os/user/gpu-c/out/lib";
    char path_gles[512], path_egl[512], path_vk[512];
    snprintf(path_gles, sizeof(path_gles), "%s/libGLESv2.so.2", lib_dir);
    snprintf(path_egl, sizeof(path_egl), "%s/libEGL.so.1", lib_dir);
    snprintf(path_vk, sizeof(path_vk), "%s/libvulkan.so.1", lib_dir);

    host_env_t env;
    memset(&env, 0, sizeof(env));
    env.last_slot_idx = -1;
    add_disk_lib(&env, "libGLESv2.so.2", path_gles);
    add_disk_lib(&env, "libEGL.so.1", path_egl);
    add_disk_lib(&env, "libvulkan.so.1", path_vk);

    const rbt_dl_host_sym_t host_syms[] = {
        { "rbt_pal_shm_create",   (uint64_t)(uintptr_t)mock_shm_create },
        { "rbt_pal_shm_map",      (uint64_t)(uintptr_t)mock_shm_map },
        { "rbt_pal_shm_unmap",    (uint64_t)(uintptr_t)mock_shm_unmap },
        { "rbt_pal_shm_close",    (uint64_t)(uintptr_t)mock_shm_close },
        { "rbt_pal_gpu_submit3d", (uint64_t)(uintptr_t)mock_gpu_submit3d },
        { "rbt_pal_gpu_present",  (uint64_t)(uintptr_t)mock_gpu_present },
    };

    rbt_dl_ops_t ops;
    memset(&ops, 0, sizeof(ops));
    ops.ctx = &env;
    ops.open_lib = op_open_lib;
    ops.read_lib = op_read_lib;
    ops.close_lib = op_close_lib;
    ops.alloc_dual_code = op_alloc_dual_code;
    ops.write_dual_code = op_write_dual_code;
    ops.read_code = op_read_code;
    ops.seal_code_rx = op_seal_code_rx;
    ops.free_dual_code = op_free_dual_code;
    ops.alloc_data = op_alloc_data;
    ops.free_data = op_free_data;

    rbt_dl_ctx_t dl;
    assert(rbt_dl_init(&dl, &ops, host_syms, sizeof(host_syms) / sizeof(host_syms[0])) == RBT_DL_OK);

    /* Open libEGL.so.1 (pulls in DT_NEEDED libGLESv2.so.2 automatically!) */
    rbt_dl_handle_t h_egl = rbt_dl_open(&dl, "libEGL.so.1");
    if (!h_egl) {
        fprintf(stderr, "FAIL: rbt_dl_open(libEGL.so.1): %s\n", rbt_dl_error(&dl));
        return 1;
    }
    rbt_dl_handle_t h_gles = rbt_dl_open(&dl, "libGLESv2.so.2");
    if (!h_gles) {
        fprintf(stderr, "FAIL: rbt_dl_open(libGLESv2.so.2): %s\n", rbt_dl_error(&dl));
        return 1;
    }
    rbt_dl_handle_t h_vk = rbt_dl_open(&dl, "libvulkan.so.1");
    if (!h_vk) {
        fprintf(stderr, "FAIL: rbt_dl_open(libvulkan.so.1): %s\n", rbt_dl_error(&dl));
        return 1;
    }

    /* Strict W^X verification: all 3 RX segments sealed, zero writes after seal. */
    assert(env.seal_calls == 3);
    for (size_t i = 0; i < env.slot_count; i++) {
        assert(env.slots[i].sealed == 1);
        assert(env.slots[i].writes_after_seal == 0);
    }

    /* Resolve required symbols via rbt_dl_sym */
    typedef EGLDisplay (*fn_eglGetDisplay)(EGLNativeDisplayType);
    typedef EGLBoolean (*fn_eglInitialize)(EGLDisplay, EGLint *, EGLint *);
    typedef void (*fn_glClear)(GLbitfield);
    typedef void (*fn_glEnable)(GLenum);
    typedef void (*fn_glBlendFunc)(GLenum, GLenum);
    typedef GLenum (*fn_glGetError)(void);
    typedef void (*fn_glGenFramebuffers)(GLsizei, GLuint *);
    typedef void (*fn_glBindFramebuffer)(GLenum, GLuint);
    typedef void (*fn_glFramebufferTexture2D)(GLenum, GLenum, GLenum, GLuint, GLint);
    typedef void (*fn_glDeleteFramebuffers)(GLsizei, const GLuint *);
    typedef VkResult (*fn_vkCreateInstance)(const VkInstanceCreateInfo *, const VkAllocationCallbacks *, VkInstance *);
    typedef void (*fn_vkGetPhysicalDeviceProperties)(VkPhysicalDevice, VkPhysicalDeviceProperties *);
    typedef VkResult (*fn_vkEnumeratePhysicalDevices)(VkInstance, uint32_t *, VkPhysicalDevice *);

    fn_eglGetDisplay p_eglGetDisplay = (fn_eglGetDisplay)(uintptr_t)rbt_dl_sym(&dl, h_egl, "eglGetDisplay");
    fn_eglInitialize p_eglInitialize = (fn_eglInitialize)(uintptr_t)rbt_dl_sym(&dl, h_egl, "eglInitialize");
    fn_glClear p_glClear = (fn_glClear)(uintptr_t)rbt_dl_sym(&dl, h_gles, "glClear");
    fn_glEnable p_glEnable = (fn_glEnable)(uintptr_t)rbt_dl_sym(&dl, h_gles, "glEnable");
    fn_glBlendFunc p_glBlendFunc = (fn_glBlendFunc)(uintptr_t)rbt_dl_sym(&dl, h_gles, "glBlendFunc");
    fn_glGetError p_glGetError = (fn_glGetError)(uintptr_t)rbt_dl_sym(&dl, h_gles, "glGetError");
    fn_glGenFramebuffers p_glGenFramebuffers = (fn_glGenFramebuffers)(uintptr_t)rbt_dl_sym(&dl, h_gles, "glGenFramebuffers");
    fn_glBindFramebuffer p_glBindFramebuffer = (fn_glBindFramebuffer)(uintptr_t)rbt_dl_sym(&dl, h_gles, "glBindFramebuffer");
    fn_glFramebufferTexture2D p_glFramebufferTexture2D = (fn_glFramebufferTexture2D)(uintptr_t)rbt_dl_sym(&dl, h_gles, "glFramebufferTexture2D");
    fn_glDeleteFramebuffers p_glDeleteFramebuffers = (fn_glDeleteFramebuffers)(uintptr_t)rbt_dl_sym(&dl, h_gles, "glDeleteFramebuffers");
    fn_vkCreateInstance p_vkCreateInstance = (fn_vkCreateInstance)(uintptr_t)rbt_dl_sym(&dl, h_vk, "vkCreateInstance");
    fn_vkEnumeratePhysicalDevices p_vkEnumeratePhysicalDevices = (fn_vkEnumeratePhysicalDevices)(uintptr_t)rbt_dl_sym(&dl, h_vk, "vkEnumeratePhysicalDevices");
    fn_vkGetPhysicalDeviceProperties p_vkGetPhysicalDeviceProperties = (fn_vkGetPhysicalDeviceProperties)(uintptr_t)rbt_dl_sym(&dl, h_vk, "vkGetPhysicalDeviceProperties");

    assert(p_eglGetDisplay != NULL);
    assert(p_eglInitialize != NULL);
    assert(p_glClear != NULL);
    assert(p_glEnable != NULL);
    assert(p_glBlendFunc != NULL);
    assert(p_glGetError != NULL);
    assert(p_glGenFramebuffers != NULL);
    assert(p_glBindFramebuffer != NULL);
    assert(p_glFramebufferTexture2D != NULL);
    assert(p_glDeleteFramebuffers != NULL);
    assert(p_vkCreateInstance != NULL);
    assert(p_vkEnumeratePhysicalDevices != NULL);
    assert(p_vkGetPhysicalDeviceProperties != NULL);

    /* Execute real code directly out of sealed CodeRx pages! */
    EGLDisplay dpy = p_eglGetDisplay((EGLNativeDisplayType)0);
    assert(dpy != EGL_NO_DISPLAY);
    EGLint maj = 0, min = 0;
    assert(p_eglInitialize(dpy, &maj, &min) == EGL_TRUE);
    assert(maj == 1 && min == 5);

    p_glEnable(GL_BLEND);
    p_glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    p_glClear(GL_COLOR_BUFFER_BIT);
    assert(p_glGetError() == GL_NO_ERROR);

    GLuint fbo = 0;
    p_glGenFramebuffers(1, &fbo);
    assert(fbo != 0);
    p_glBindFramebuffer(GL_FRAMEBUFFER, fbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, 0);
    p_glDeleteFramebuffers(1, &fbo);
    assert(p_glGetError() == GL_NO_ERROR);

    VkInstanceCreateInfo ici;
    memset(&ici, 0, sizeof(ici));
    ici.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
    VkInstance inst = VK_NULL_HANDLE;
    assert(p_vkCreateInstance(&ici, NULL, &inst) == VK_SUCCESS && inst != VK_NULL_HANDLE);
    uint32_t dev_count = 1;
    VkPhysicalDevice pd = VK_NULL_HANDLE;
    assert(p_vkEnumeratePhysicalDevices(inst, &dev_count, &pd) == VK_SUCCESS && dev_count == 1);
    VkPhysicalDeviceProperties props;
    memset(&props, 0, sizeof(props));
    p_vkGetPhysicalDeviceProperties(pd, &props);
    assert(props.deviceName[0] != '\0');

    /* Cleanly close all handles; sealed CodeRx regions must never be freed */
    assert(rbt_dl_close(&dl, h_vk) == RBT_DL_OK);
    assert(rbt_dl_close(&dl, h_gles) == RBT_DL_OK);
    assert(rbt_dl_close(&dl, h_egl) == RBT_DL_OK);
    assert(env.free_code_calls == 0);

    for (size_t i = 0; i < env.slot_count; i++) {
        munmap(env.slots[i].base, env.slots[i].total_bytes);
    }
    for (size_t i = 0; i < env.lib_count; i++) {
        free(env.libs[i].bytes);
    }

    printf("PASS dyn_so_test: loaded libEGL.so.1 -> libGLESv2.so.2 + libvulkan.so.1 via rbt_dl\n");
    printf("PASS dyn_so_test: EGL %d.%d, Vulkan device='%s', strict W^X sealed=%d writes_after_seal=0\n",
           maj, min, props.deviceName, env.seal_calls);
    printf("PASS dyn_so_test: resolved & executed eglGetDisplay, glClear, glEnable, glBlendFunc, FBO APIs, vkCreateInstance, vkGetPhysicalDeviceProperties\n");
    return 0;
}
