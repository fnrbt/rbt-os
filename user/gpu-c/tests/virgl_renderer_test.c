/* From user/gpu-c, with libvirglrenderer-dev installed:
 * cc -std=c11 -fvisibility=hidden -DRBT_GPU_DEMO_NO_MAIN -I../dotnet-pal -Iinclude -Isrc \
 *   tests/virgl_renderer_test.c demos/{gles,vk}_3d_demo.c \
 *   src/{rbt_egl,rbt_gles2,rbt_vulkan,glsl_tgsi,spirv_tgsi}.c -lvirglrenderer -o /tmp/virgl_renderer_test
 * EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 /tmp/virgl_renderer_test
 * Hide the guest's GL symbols from libvirglrenderer and the host EGL loader.
 */
#define _GNU_SOURCE
#include <stdio.h>
#include <stdint.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/uio.h>
#include <unistd.h>
#include <virgl/virglrenderer.h>
#include "rbt_pal.h"
#include "rbt_virgl_proto.h"

struct virgl_box { int32_t x, y, z, w, h, d; };
static struct { size_t size; uint8_t *ptr; } maps[32];

int64_t rbt_pal_shm_create(size_t pages, uint32_t rights) {
    (void)rights;
    int fd = memfd_create("gpu1", MFD_CLOEXEC);
    if (fd < 0) return -1;
    if (fd >= 32 || ftruncate(fd, pages * 4096)) { close(fd); return -1; }
    maps[fd].size = pages * 4096;
    return fd;
}

int rbt_pal_shm_map(int64_t fd, uint64_t hint, size_t off, size_t pages, uint32_t prot, uint64_t *addr) {
    (void)hint; (void)prot;
    if (off || pages * 4096 != maps[fd].size) return -1;
    void *ptr = mmap(NULL, maps[fd].size, PROT_READ|PROT_WRITE, MAP_SHARED, fd, 0);
    if (ptr == MAP_FAILED) return -1;
    maps[fd].ptr = ptr;
    *addr = (uintptr_t)ptr;
    return 0;
}
int rbt_pal_shm_unmap(void *ptr) {
    for (int fd = 0; fd < 32; ++fd) {
        if (maps[fd].ptr == ptr) {
            maps[fd].ptr = NULL;
            return munmap(ptr, maps[fd].size);
        }
    }
    return -1;
}
int rbt_pal_shm_close(int64_t fd) { return close(fd); }
int64_t rbt_pal_write_log(uint64_t cap, const void *text, size_t len) {
    (void)cap;
    return fwrite(text, 1, len, stdout);
}

int rbt_pal_gpu_submit3d(uint64_t cap, const rbt_pal_gpu_res_t *res, size_t n,
                         const uint32_t *words, size_t count, int64_t fd,
                         uint64_t up, uint32_t len, int32_t rb, uint64_t off, uint32_t size) {
    (void)cap;
    static const uint32_t formats[] = { 0, RBT_VIRGL_FMT_B8G8R8A8_UNORM, RBT_VIRGL_FMT_R8G8B8A8_UNORM,
                                        RBT_VIRGL_FMT_R8_UNORM, RBT_VIRGL_FMT_Z32_FLOAT };
    if (up + len > maps[fd].size || off + size > maps[fd].size || rb < 0 || (size_t)rb >= n) return -1;
    if (virgl_renderer_context_create(1, 3, "RBT")) return -1;
    size_t created = 0;
    int status = -1;
    for (size_t i = 0; i < n; i++) {
        const rbt_pal_gpu_res_t *r = &res[i];
        if (r->format < 1 || r->format > 4) goto done;
        struct virgl_renderer_resource_create_args args = {
            .handle = r->client_res_id, .target = r->target, .format = formats[r->format], .bind = r->bind,
            .width = r->width, .height = r->height, .depth = 1, .array_size = 1
        };
        if (virgl_renderer_resource_create(&args, NULL, 0)) goto done;
        created++;
        virgl_renderer_ctx_attach_resource(1, args.handle);
        if (r->upload_bytes) {
            if ((uint64_t)r->upload_offset + r->upload_bytes > len) goto done;
            struct virgl_box box = { 0, 0, 0, r->width, r->height, 1 };
            struct iovec io = { maps[fd].ptr + up + r->upload_offset, r->upload_bytes };
            if (virgl_renderer_transfer_write_iov(args.handle, 1, 0, r->upload_bytes / r->height,
                                                  r->upload_bytes, &box, 0, &io, 1)) goto done;
        }
    }
    if (virgl_renderer_submit_cmd((void *)words, 1, count)) goto done;
    struct virgl_box box = { 0, 0, 0, res[rb].width, res[rb].height, 1 };
    struct iovec io = { maps[fd].ptr + off, size };
    status = virgl_renderer_transfer_read_iov(res[rb].client_res_id, 1, 0, box.w*4, size, &box, 0, &io, 1);
done:
    virgl_renderer_context_destroy(1);
    while (created) virgl_renderer_resource_unref(res[--created].client_res_id);
    return status;
}

/* Headless scanout: read the submitted image through the shared file, not the
 * guest's mapping. The demos verify the actual rendered pixel values. */
static int presented;
int rbt_pal_gpu_present(uint64_t cap, int64_t fd, uint64_t offset, uint32_t w, uint32_t h) {
    (void)cap;
    uint32_t pixel;
    if (offset + (uint64_t)w*h*4 > maps[fd].size || pread(fd, &pixel, 4, offset + 4*(w*(h/2)+w/2)) != 4 || !pixel)
        return -1;
    presented++;
    return 0;
}

extern int gles_3d_demo_main(void);
extern int vk_3d_demo_main(void);
int main(void) {
    struct virgl_renderer_callbacks callbacks = { .version = 1 };
    if (virgl_renderer_init(&callbacks, VIRGL_RENDERER_USE_EGL | VIRGL_RENDERER_USE_SURFACELESS, &callbacks)) return 1;
    int vk = vk_3d_demo_main();
    int gl = gles_3d_demo_main();
    virgl_renderer_cleanup(&callbacks);
    return vk || gl || presented != 2;
}
