/*
 * Userspace probe for the amdgpu DRM driver running against the vfio-user fake
 * GPU backend. Companion to drm_kms_probe.c (i915 path).
 *
 * Walks the AMDGPU_INFO query surface, then the render-node BO/CTX surface,
 * then modeset resources. Each ioctl logs a one-line "name rc=... key=value"
 * record so missing emulation in fake_gpu_vfio_user.py is pinpointed.
 *
 * Run inside the harness initramfs (busybox), no libdrm dependency.
 */

#include <drm/drm.h>
#include <drm/drm_mode.h>
#include <drm/amdgpu_drm.h>
#include <linux/kfd_ioctl.h>
#include <errno.h>
#include <fcntl.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>

static int g_pass = 0;
static int g_fail = 0;

static int try_ioctl(int fd, unsigned long request, void *arg, const char *name)
{
    int rc;
    do {
        rc = ioctl(fd, request, arg);
    } while (rc < 0 && errno == EINTR);

    if (rc < 0) {
        fprintf(stderr, "[amdgpu] %s rc=-1 errno=%d (%s)\n",
                name, errno, strerror(errno));
        g_fail++;
    } else {
        g_pass++;
    }
    return rc;
}

static int open_amdgpu_node(const char *path)
{
    int fd = open(path, O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        fprintf(stderr, "[amdgpu] open %s rc=-1 errno=%d (%s)\n",
                path, errno, strerror(errno));
        return -1;
    }
    return fd;
}

static void hexdump_u8(const __u8 *buf, size_t n, const char *label)
{
    /* Print up to first non-zero terminated chunk as a string, fall back to hex */
    int printable = 1;
    for (size_t i = 0; i < n && buf[i]; i++) {
        if (buf[i] < 0x20 || buf[i] > 0x7e) {
            printable = 0;
            break;
        }
    }
    if (printable && buf[0]) {
        printf("[amdgpu]   %s=\"%.*s\"\n", label, (int)n, buf);
    } else {
        printf("[amdgpu]   %s=", label);
        for (size_t i = 0; i < n && i < 32; i++) {
            printf("%02x", buf[i]);
        }
        printf("%s\n", n > 32 ? "..." : "");
    }
}

static int do_info(int fd, __u32 query, void *out, __u32 size,
                   const char *name, void *extra, size_t extra_size)
{
    struct drm_amdgpu_info req;
    memset(&req, 0, sizeof(req));
    memset(out, 0, size);
    req.return_pointer = (uintptr_t)out;
    req.return_size = size;
    req.query = query;
    if (extra && extra_size <= sizeof(req) - offsetof(struct drm_amdgpu_info, mode_crtc)) {
        memcpy((char *)&req + offsetof(struct drm_amdgpu_info, mode_crtc),
               extra, extra_size);
    }
    return try_ioctl(fd, DRM_IOCTL_AMDGPU_INFO, &req, name);
}

static void probe_version(int fd)
{
    char name_buf[64] = {0};
    char date_buf[64] = {0};
    char desc_buf[128] = {0};
    struct drm_version ver;
    memset(&ver, 0, sizeof(ver));
    ver.name = name_buf;
    ver.name_len = sizeof(name_buf) - 1;
    ver.date = date_buf;
    ver.date_len = sizeof(date_buf) - 1;
    ver.desc = desc_buf;
    ver.desc_len = sizeof(desc_buf) - 1;
    if (try_ioctl(fd, DRM_IOCTL_VERSION, &ver, "DRM_VERSION") == 0) {
        printf("[amdgpu] DRM_VERSION rc=0 driver=\"%s\" ver=%d.%d.%d date=\"%s\"\n",
               name_buf, ver.version_major, ver.version_minor, ver.version_patchlevel,
               date_buf);
    }
}

static void probe_accel_working(int fd)
{
    __u64 working = 0xdeadbeefdeadbeefULL;
    if (do_info(fd, AMDGPU_INFO_ACCEL_WORKING, &working, sizeof(working),
                "INFO_ACCEL_WORKING", NULL, 0) == 0) {
        printf("[amdgpu] INFO_ACCEL_WORKING rc=0 value=%llu\n",
               (unsigned long long)working);
    }
}

static void probe_dev_info(int fd)
{
    struct drm_amdgpu_info_device dev;
    if (do_info(fd, AMDGPU_INFO_DEV_INFO, &dev, sizeof(dev),
                "INFO_DEV_INFO", NULL, 0) == 0) {
        printf("[amdgpu] INFO_DEV_INFO rc=0 pci=0x%04x rev=0x%02x family=0x%x"
               " se=%u sa_per_se=%u cu=%u rb=%u/%u max_eng=%llu max_mem=%llu"
               " vram_type=%u vram_bits=%u\n",
               dev.device_id, dev.pci_rev, dev.family,
               dev.num_shader_engines, dev.num_shader_arrays_per_engine,
               dev.cu_active_number, dev.num_rb_pipes, dev.enabled_rb_pipes_mask,
               (unsigned long long)dev.max_engine_clock,
               (unsigned long long)dev.max_memory_clock,
               dev.vram_type, dev.vram_bit_width);
        printf("[amdgpu]   va_offset=0x%llx va_max=0x%llx va_align=0x%x"
               " gart_page=%u gpu_counter=%u\n",
               (unsigned long long)dev.virtual_address_offset,
               (unsigned long long)dev.virtual_address_max,
               dev.virtual_address_alignment,
               dev.gart_page_size, dev.gpu_counter_freq);
    }
}

static void probe_vram_gtt(int fd)
{
    struct drm_amdgpu_info_vram_gtt v;
    if (do_info(fd, AMDGPU_INFO_VRAM_GTT, &v, sizeof(v),
                "INFO_VRAM_GTT", NULL, 0) == 0) {
        printf("[amdgpu] INFO_VRAM_GTT rc=0 vram=%lluM cpu_vram=%lluM gtt=%lluM\n",
               (unsigned long long)(v.vram_size >> 20),
               (unsigned long long)(v.vram_cpu_accessible_size >> 20),
               (unsigned long long)(v.gtt_size >> 20));
    }
}

static void probe_memory(int fd)
{
    struct drm_amdgpu_memory_info m;
    if (do_info(fd, AMDGPU_INFO_MEMORY, &m, sizeof(m),
                "INFO_MEMORY", NULL, 0) == 0) {
        printf("[amdgpu] INFO_MEMORY rc=0 vram_total=%lluM vram_usable=%lluM"
               " gtt_total=%lluM gtt_usable=%lluM\n",
               (unsigned long long)(m.vram.total_heap_size >> 20),
               (unsigned long long)(m.vram.usable_heap_size >> 20),
               (unsigned long long)(m.gtt.total_heap_size >> 20),
               (unsigned long long)(m.gtt.usable_heap_size >> 20));
    }
}

static void probe_vbios_info(int fd)
{
    struct drm_amdgpu_info_vbios v;
    struct { __u32 type; __u32 offset; } extra = { AMDGPU_INFO_VBIOS_INFO, 0 };
    if (do_info(fd, AMDGPU_INFO_VBIOS, &v, sizeof(v),
                "INFO_VBIOS_INFO", &extra, sizeof(extra)) == 0) {
        printf("[amdgpu] INFO_VBIOS_INFO rc=0 version=0x%08x\n", v.version);
        hexdump_u8(v.name, sizeof(v.name), "name");
        hexdump_u8(v.vbios_pn, sizeof(v.vbios_pn), "vbios_pn");
        hexdump_u8(v.vbios_ver_str, sizeof(v.vbios_ver_str), "vbios_ver_str");
        hexdump_u8(v.date, sizeof(v.date), "date");
    }
}

static const char *hw_ip_name(__u32 ip)
{
    switch (ip) {
    case AMDGPU_HW_IP_GFX: return "GFX";
    case AMDGPU_HW_IP_COMPUTE: return "COMPUTE";
    case AMDGPU_HW_IP_DMA: return "DMA";
    case AMDGPU_HW_IP_UVD: return "UVD";
    case AMDGPU_HW_IP_VCE: return "VCE";
    default: return "?";
    }
}

static void probe_hw_ip(int fd, __u32 type)
{
    char label[64];
    snprintf(label, sizeof(label), "INFO_HW_IP_INFO_%s", hw_ip_name(type));
    struct drm_amdgpu_info_hw_ip hw;
    struct { __u32 type; __u32 ip_instance; } extra = { type, 0 };
    if (do_info(fd, AMDGPU_INFO_HW_IP_INFO, &hw, sizeof(hw),
                label, &extra, sizeof(extra)) == 0) {
        printf("[amdgpu] %s rc=0 ver=%u.%u rings=0x%x ib_align=%u/%u caps=0x%llx\n",
               label, hw.hw_ip_version_major, hw.hw_ip_version_minor,
               hw.available_rings,
               hw.ib_start_alignment, hw.ib_size_alignment,
               (unsigned long long)hw.capabilities_flags);
    }

    __u64 count = 0;
    snprintf(label, sizeof(label), "INFO_HW_IP_COUNT_%s", hw_ip_name(type));
    if (do_info(fd, AMDGPU_INFO_HW_IP_COUNT, &count, sizeof(count),
                label, &extra, sizeof(extra)) == 0) {
        printf("[amdgpu] %s rc=0 count=%llu\n", label, (unsigned long long)count);
    }
}

static const char *fw_kind_name(__u32 k)
{
    switch (k) {
    case AMDGPU_INFO_FW_GFX_ME: return "GFX_ME";
    case AMDGPU_INFO_FW_GFX_PFP: return "GFX_PFP";
    case AMDGPU_INFO_FW_GFX_CE: return "GFX_CE";
    case AMDGPU_INFO_FW_GFX_RLC: return "GFX_RLC";
    case AMDGPU_INFO_FW_GFX_MEC: return "GFX_MEC";
    case AMDGPU_INFO_FW_SDMA: return "SDMA";
    case AMDGPU_INFO_FW_GMC: return "GMC";
    case AMDGPU_INFO_FW_SMC: return "SMC";
    default: return "?";
    }
}

static void probe_fw(int fd, __u32 kind, __u32 instance)
{
    char label[64];
    snprintf(label, sizeof(label), "INFO_FW_%s", fw_kind_name(kind));
    struct drm_amdgpu_info_firmware fw;
    struct drm_amdgpu_query_fw extra;
    memset(&extra, 0, sizeof(extra));
    extra.fw_type = kind;
    extra.ip_instance = instance;
    if (do_info(fd, AMDGPU_INFO_FW_VERSION, &fw, sizeof(fw),
                label, &extra, sizeof(extra)) == 0) {
        printf("[amdgpu] %s rc=0 ver=0x%08x feature=%u\n", label, fw.ver, fw.feature);
    }
}

/* Polaris/VI: registers on the userspace allowlist (vi_allowed_read_registers).
 * Sweep a representative sample so any blocked reads surface as ioctl failures
 * rather than going undetected. The fake backend should return whatever the
 * BAR-mapped register file contains (zero by default for most). */
static void probe_read_mmr(int fd)
{
    static const struct {
        __u32 dword_offset;
        const char *name;
    } regs[] = {
        { 0x2004, "GRBM_STATUS"      },
        { 0x2002, "GRBM_STATUS2"     },
        { 0x2005, "GRBM_STATUS_SE0"  },
        { 0x2006, "GRBM_STATUS_SE1"  },
        { 0x2008, "GRBM_STATUS_SE2"  },
        { 0x2009, "GRBM_STATUS_SE3"  },
        { 0x21A0, "CP_STAT"          },
        { 0x21A4, "CP_BUSY_STAT"     },
        { 0x3F90, "RLC_STAT"         },
    };
    for (size_t i = 0; i < sizeof(regs)/sizeof(regs[0]); i++) {
        __u32 v[1] = { 0xdeadbeef };
        struct { __u32 dword_offset, count, instance, flags; } extra = {
            regs[i].dword_offset, 1, 0xffffffffu, 0
        };
        char label[64];
        snprintf(label, sizeof(label), "INFO_READ_MMR_REG_%s", regs[i].name);
        if (do_info(fd, AMDGPU_INFO_READ_MMR_REG, v, sizeof(v),
                    label, &extra, sizeof(extra)) == 0) {
            printf("[amdgpu] %s rc=0 dword=0x%x value=0x%08x\n",
                   label, regs[i].dword_offset, v[0]);
        }
    }
}

static void probe_sensors(int fd)
{
    static const struct {
        __u32 type;
        const char *name;
    } sensors[] = {
        { 0x1, "GFX_SCLK" },
        { 0x2, "GFX_MCLK" },
        { 0x3, "GPU_TEMP" },
        { 0x4, "GPU_LOAD" },
        { 0x5, "GPU_AVG_POWER" },
        { 0x6, "VDDNB" },
        { 0x7, "VDDGFX" },
        { 0x8, "STABLE_PSTATE_GFX_SCLK" },
        { 0x9, "STABLE_PSTATE_GFX_MCLK" },
    };
    for (size_t i = 0; i < sizeof(sensors)/sizeof(sensors[0]); i++) {
        __u32 v = 0xdeadbeef;
        struct { __u32 type; } extra = { sensors[i].type };
        char label[64];
        snprintf(label, sizeof(label), "INFO_SENSOR_%s", sensors[i].name);
        if (do_info(fd, AMDGPU_INFO_SENSOR, &v, sizeof(v),
                    label, &extra, sizeof(extra)) == 0) {
            printf("[amdgpu] %s rc=0 value=%u\n", label, v);
        }
    }
}

static void probe_misc_info(int fd)
{
    __u64 u64v = 0;
    if (do_info(fd, AMDGPU_INFO_TIMESTAMP, &u64v, sizeof(u64v),
                "INFO_TIMESTAMP", NULL, 0) == 0) {
        printf("[amdgpu] INFO_TIMESTAMP rc=0 value=%llu\n",
               (unsigned long long)u64v);
    }
    u64v = 0;
    if (do_info(fd, AMDGPU_INFO_NUM_BYTES_MOVED, &u64v, sizeof(u64v),
                "INFO_NUM_BYTES_MOVED", NULL, 0) == 0) {
        printf("[amdgpu] INFO_NUM_BYTES_MOVED rc=0 value=%llu\n",
               (unsigned long long)u64v);
    }
    u64v = 0;
    if (do_info(fd, AMDGPU_INFO_VRAM_USAGE, &u64v, sizeof(u64v),
                "INFO_VRAM_USAGE", NULL, 0) == 0) {
        printf("[amdgpu] INFO_VRAM_USAGE rc=0 value=%lluK\n",
               (unsigned long long)(u64v >> 10));
    }
    u64v = 0;
    if (do_info(fd, AMDGPU_INFO_GTT_USAGE, &u64v, sizeof(u64v),
                "INFO_GTT_USAGE", NULL, 0) == 0) {
        printf("[amdgpu] INFO_GTT_USAGE rc=0 value=%lluK\n",
               (unsigned long long)(u64v >> 10));
    }
    u64v = 0;
    if (do_info(fd, AMDGPU_INFO_VIS_VRAM_USAGE, &u64v, sizeof(u64v),
                "INFO_VIS_VRAM_USAGE", NULL, 0) == 0) {
        printf("[amdgpu] INFO_VIS_VRAM_USAGE rc=0 value=%lluK\n",
               (unsigned long long)(u64v >> 10));
    }
    struct drm_amdgpu_info_gds gds;
    if (do_info(fd, AMDGPU_INFO_GDS_CONFIG, &gds, sizeof(gds),
                "INFO_GDS_CONFIG", NULL, 0) == 0) {
        printf("[amdgpu] INFO_GDS_CONFIG rc=0 gds_total=%u gws_gfx=%u oa_gfx=%u\n",
               gds.gds_total_size, gds.gws_per_gfx_partition, gds.oa_per_gfx_partition);
    }
}

static void probe_resources(int fd)
{
    struct drm_mode_card_res res;
    memset(&res, 0, sizeof(res));
    if (try_ioctl(fd, DRM_IOCTL_MODE_GETRESOURCES, &res, "MODE_GETRESOURCES_SZ") < 0)
        return;
    printf("[amdgpu] MODE_GETRESOURCES rc=0 fb=%u crtc=%u conn=%u enc=%u"
           " min=%ux%u max=%ux%u\n",
           res.count_fbs, res.count_crtcs, res.count_connectors,
           res.count_encoders, res.min_width, res.min_height,
           res.max_width, res.max_height);

    if (res.count_connectors == 0)
        return;

    uint32_t conns[16] = {0};
    uint32_t crtcs[16] = {0};
    uint32_t encs[16] = {0};
    if (res.count_connectors > 16) res.count_connectors = 16;
    if (res.count_crtcs > 16) res.count_crtcs = 16;
    if (res.count_encoders > 16) res.count_encoders = 16;
    res.connector_id_ptr = (uintptr_t)conns;
    res.crtc_id_ptr = (uintptr_t)crtcs;
    res.encoder_id_ptr = (uintptr_t)encs;
    if (try_ioctl(fd, DRM_IOCTL_MODE_GETRESOURCES, &res, "MODE_GETRESOURCES_FULL") < 0)
        return;

    for (uint32_t i = 0; i < res.count_connectors; i++) {
        struct drm_mode_get_connector conn;
        memset(&conn, 0, sizeof(conn));
        conn.connector_id = conns[i];
        if (try_ioctl(fd, DRM_IOCTL_MODE_GETCONNECTOR, &conn, "MODE_GETCONNECTOR") < 0)
            continue;
        printf("[amdgpu] MODE_GETCONNECTOR rc=0 id=%u type=%u type_id=%u"
               " connection=%u modes=%u w=%ummx%umm\n",
               conn.connector_id, conn.connector_type, conn.connector_type_id,
               conn.connection, conn.count_modes, conn.mm_width, conn.mm_height);
    }
}

/* PM4 TYPE3 NOP packet: a single-dword header. The count field is unused for
 * NOPs on gfx_v8 — each NOP is exactly 1 dword. */
#define PM4_NOP_HEADER 0xC0001000u

/* Minimal CS submission: alloc a 4K IB BO in GTT, map it at GPU VA `ib_va`,
 * write 4 NOPs in the IP-appropriate encoding, build a 1-entry BO_LIST,
 * submit on the requested ring, WAIT_CS with absolute deadline.
 *
 * PM4 NOP (GFX/COMPUTE): 0xC0001000 single-dword header.
 * SDMA NOP: 0x00000000 single-dword header (op=0, sub_op=0, count=0). */
static void probe_cs_submission_ip(int fd, uint32_t ctx_id, __u32 ip_type,
                                   const char *label, __u64 ib_va)
{
    const __u64 ib_size = 4096;

    printf("[amdgpu] --- CS submission on %s ring ---\n", label);
    /* IB BO in GTT, CPU-mappable */
    union drm_amdgpu_gem_create gc;
    memset(&gc, 0, sizeof(gc));
    gc.in.bo_size = ib_size;
    gc.in.alignment = 4096;
    gc.in.domains = AMDGPU_GEM_DOMAIN_GTT;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_CREATE, &gc, "CS_IB_BO_CREATE") < 0)
        return;
    uint32_t ib_handle = gc.out.handle;
    printf("[amdgpu] CS_IB_BO_CREATE.%s rc=0 handle=%u size=%llu\n",
           label, ib_handle, (unsigned long long)ib_size);

    /* Map BO into GPU VM at ib_va */
    struct drm_amdgpu_gem_va va;
    memset(&va, 0, sizeof(va));
    va.handle = ib_handle;
    va.operation = AMDGPU_VA_OP_MAP;
    va.flags = AMDGPU_VM_PAGE_READABLE | AMDGPU_VM_PAGE_WRITEABLE | AMDGPU_VM_PAGE_EXECUTABLE;
    va.va_address = ib_va;
    va.offset_in_bo = 0;
    va.map_size = ib_size;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_VA, &va, "CS_IB_GEM_VA_MAP") < 0)
        return;
    printf("[amdgpu] CS_IB_GEM_VA_MAP.%s rc=0 va=0x%llx size=%llu\n",
           label, (unsigned long long)ib_va, (unsigned long long)ib_size);

    /* mmap + write PM4 NOPs into the IB */
    union drm_amdgpu_gem_mmap gm;
    memset(&gm, 0, sizeof(gm));
    gm.in.handle = ib_handle;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_MMAP, &gm, "CS_IB_GEM_MMAP") < 0)
        return;
    void *ib_cpu = mmap(NULL, ib_size, PROT_READ | PROT_WRITE, MAP_SHARED,
                        fd, gm.out.addr_ptr);
    if (ib_cpu == MAP_FAILED) {
        fprintf(stderr, "[amdgpu] CS_IB_MMAP rc=-1 errno=%d (%s)\n",
                errno, strerror(errno));
        g_fail++;
        return;
    }
    g_pass++;
    uint32_t *ib = (uint32_t *)ib_cpu;
    /* IP-specific NOP encoding. SDMA NOP = all-zero header. PM4 NOP for
     * GFX/COMPUTE = 0xC0001000. 4 single-dword NOPs in either case. */
    uint32_t nop = (ip_type == AMDGPU_HW_IP_DMA) ? 0x00000000u : PM4_NOP_HEADER;
    ib[0] = nop;
    ib[1] = nop;
    ib[2] = nop;
    ib[3] = nop;
    __u32 ib_bytes_used = 16;
    msync(ib_cpu, ib_size, MS_SYNC);
    printf("[amdgpu] CS_IB_FILL.%s rc=0 bytes=%u first=0x%08x\n",
           label, ib_bytes_used, ib[0]);

    /* BO_LIST: just the IB BO */
    struct drm_amdgpu_bo_list_entry entry;
    memset(&entry, 0, sizeof(entry));
    entry.bo_handle = ib_handle;
    entry.bo_priority = 0;

    union drm_amdgpu_bo_list bl;
    memset(&bl, 0, sizeof(bl));
    bl.in.operation = AMDGPU_BO_LIST_OP_CREATE;
    bl.in.bo_number = 1;
    bl.in.bo_info_size = sizeof(entry);
    bl.in.bo_info_ptr = (uintptr_t)&entry;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_BO_LIST, &bl, "CS_BO_LIST_CREATE") < 0)
        goto cleanup_mmap;
    uint32_t bo_list_handle = bl.out.list_handle;
    printf("[amdgpu] CS_BO_LIST_CREATE.%s rc=0 list=%u\n",
           label, bo_list_handle);

    /* Build CS chunk pointing at our IB */
    struct drm_amdgpu_cs_chunk_ib ib_chunk;
    memset(&ib_chunk, 0, sizeof(ib_chunk));
    ib_chunk.flags = 0;
    ib_chunk.va_start = ib_va;
    ib_chunk.ib_bytes = ib_bytes_used;
    ib_chunk.ip_type = ip_type;
    ib_chunk.ip_instance = 0;
    ib_chunk.ring = 0;

    struct drm_amdgpu_cs_chunk chunk;
    memset(&chunk, 0, sizeof(chunk));
    chunk.chunk_id = AMDGPU_CHUNK_ID_IB;
    chunk.length_dw = sizeof(ib_chunk) / 4;
    chunk.chunk_data = (uintptr_t)&ib_chunk;

    uint64_t chunk_ptr_array[1] = { (uintptr_t)&chunk };

    union drm_amdgpu_cs cs;
    memset(&cs, 0, sizeof(cs));
    cs.in.ctx_id = ctx_id;
    cs.in.bo_list_handle = bo_list_handle;
    cs.in.num_chunks = 1;
    cs.in.chunks = (uintptr_t)chunk_ptr_array;

    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_CS, &cs, "CS_SUBMIT") < 0)
        goto cleanup_bolist;
    uint64_t fence = cs.out.handle;
    printf("[amdgpu] CS_SUBMIT.%s rc=0 fence=0x%llx\n",
           label, (unsigned long long)fence);

    /* WAIT_CS expects an absolute monotonic deadline (drm_timeout_abs_to_jiffies),
     * not a relative duration. Pass now + 5s. */
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    uint64_t deadline_ns = (uint64_t)ts.tv_sec * 1000000000ull
                          + (uint64_t)ts.tv_nsec + 5000000000ull;
    union drm_amdgpu_wait_cs wcs;
    memset(&wcs, 0, sizeof(wcs));
    wcs.in.handle = fence;
    wcs.in.timeout = deadline_ns;
    wcs.in.ip_type = ip_type;
    wcs.in.ip_instance = 0;
    wcs.in.ring = 0;
    wcs.in.ctx_id = ctx_id;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_WAIT_CS, &wcs, "CS_WAIT") == 0) {
        printf("[amdgpu] CS_WAIT.%s rc=0 status=%llu (%s)\n",
               label, (unsigned long long)wcs.out.status,
               wcs.out.status == 0 ? "completed" : "still-busy");
    }

cleanup_bolist:
    memset(&bl, 0, sizeof(bl));
    bl.in.operation = AMDGPU_BO_LIST_OP_DESTROY;
    bl.in.list_handle = bo_list_handle;
    try_ioctl(fd, DRM_IOCTL_AMDGPU_BO_LIST, &bl, "CS_BO_LIST_DESTROY");

cleanup_mmap:
    munmap(ib_cpu, ib_size);
}

/* /dev/kfd surface — only exists if PCIe atomic-op cap is advertised and kfd
 * init succeeded. Calls GET_VERSION + GET_PROCESS_APERTURES (legacy form). */
static void probe_kfd(void)
{
    int fd = open("/dev/kfd", O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        fprintf(stderr, "[amdgpu] /dev/kfd open rc=-1 errno=%d (%s)\n",
                errno, strerror(errno));
        return;
    }
    printf("[amdgpu] === kfd node /dev/kfd ===\n");

    struct kfd_ioctl_get_version_args ver;
    memset(&ver, 0, sizeof(ver));
    if (try_ioctl(fd, AMDKFD_IOC_GET_VERSION, &ver, "KFD_GET_VERSION") == 0) {
        printf("[amdgpu] KFD_GET_VERSION rc=0 major=%u minor=%u\n",
               ver.major_version, ver.minor_version);
    }

    struct kfd_ioctl_get_process_apertures_args ap;
    memset(&ap, 0, sizeof(ap));
    uint32_t gpu_id = 0;
    if (try_ioctl(fd, AMDKFD_IOC_GET_PROCESS_APERTURES, &ap,
                  "KFD_GET_PROCESS_APERTURES") == 0) {
        printf("[amdgpu] KFD_GET_PROCESS_APERTURES rc=0 nodes=%u\n",
               ap.num_of_nodes);
        for (unsigned i = 0; i < ap.num_of_nodes && i < 7; i++) {
            gpu_id = ap.process_apertures[i].gpu_id;
            printf("[amdgpu]   node[%u] gpu_id=%u lds=%llx..%llx gpuvm=%llx..%llx\n",
                   i, gpu_id,
                   (unsigned long long)ap.process_apertures[i].lds_base,
                   (unsigned long long)ap.process_apertures[i].lds_limit,
                   (unsigned long long)ap.process_apertures[i].gpuvm_base,
                   (unsigned long long)ap.process_apertures[i].gpuvm_limit);
        }
    }

    /* Clock counters — first sensor-ish data path through kfd. */
    struct kfd_ioctl_get_clock_counters_args clk;
    memset(&clk, 0, sizeof(clk));
    clk.gpu_id = gpu_id;
    if (try_ioctl(fd, AMDKFD_IOC_GET_CLOCK_COUNTERS, &clk,
                  "KFD_GET_CLOCK_COUNTERS") == 0) {
        printf("[amdgpu] KFD_GET_CLOCK_COUNTERS rc=0 gpu_clk=%llu cpu_clk=%llu "
               "sys_clk=%llu sys_freq=%llu\n",
               (unsigned long long)clk.gpu_clock_counter,
               (unsigned long long)clk.cpu_clock_counter,
               (unsigned long long)clk.system_clock_counter,
               (unsigned long long)clk.system_clock_freq);
    }

    /* ACQUIRE_VM — binds a drm render fd as this kfd process's VM. */
    int drm_render = open("/dev/dri/renderD128", O_RDWR | O_CLOEXEC);
    if (drm_render >= 0 && gpu_id) {
        struct kfd_ioctl_acquire_vm_args avm;
        memset(&avm, 0, sizeof(avm));
        avm.drm_fd = (uint32_t)drm_render;
        avm.gpu_id = gpu_id;
        if (try_ioctl(fd, AMDKFD_IOC_ACQUIRE_VM, &avm, "KFD_ACQUIRE_VM") == 0) {
            printf("[amdgpu] KFD_ACQUIRE_VM rc=0 gpu_id=%u\n", gpu_id);
        }

        /* ALLOC_MEMORY_OF_GPU — kfd-tracked allocation. */
        struct kfd_ioctl_alloc_memory_of_gpu_args alloc;
        memset(&alloc, 0, sizeof(alloc));
        alloc.size = 4096;
        alloc.va_addr = 0x600000;
        alloc.gpu_id = gpu_id;
        alloc.flags = KFD_IOC_ALLOC_MEM_FLAGS_GTT;
        if (try_ioctl(fd, AMDKFD_IOC_ALLOC_MEMORY_OF_GPU, &alloc,
                      "KFD_ALLOC_MEMORY_OF_GPU") == 0) {
            printf("[amdgpu] KFD_ALLOC_MEMORY_OF_GPU rc=0 handle=0x%llx "
                   "mmap_offset=0x%llx\n",
                   (unsigned long long)alloc.handle,
                   (unsigned long long)alloc.mmap_offset);
            /* Free what we just allocated to keep the state clean. */
            struct kfd_ioctl_free_memory_of_gpu_args freeargs;
            memset(&freeargs, 0, sizeof(freeargs));
            freeargs.handle = alloc.handle;
            try_ioctl(fd, AMDKFD_IOC_FREE_MEMORY_OF_GPU, &freeargs,
                      "KFD_FREE_MEMORY_OF_GPU");
        }
        close(drm_render);
    } else if (drm_render < 0) {
        fprintf(stderr, "[amdgpu] open /dev/dri/renderD128 for kfd rc=-1 errno=%d\n",
                errno);
        g_fail++;
    }

    close(fd);
}

/* Forward decl — defined below */
static int alloc_mapped_bo(int fd, uint64_t va, uint32_t *out_handle,
                           uint64_t *out_mmap_offset, const char *label);

/* PACKET3 header builder. count = num_data_dwords - 1 (so total packet
 * length = count + 2 dwords including header). */
#define PACKET3_HEADER(op, count) (0xC0000000u | (((count) & 0x3FFFu) << 16) | (((op) & 0xFFu) << 8))
#define PACKET3_SET_SH_REG 0x76
#define PACKET3_DISPATCH_DIRECT 0x15

/* Polaris VI compute SH-register dword offsets (relative to 0x2C00 base) */
#define mmCOMPUTE_NUM_THREAD_X 0x207
#define mmCOMPUTE_NUM_THREAD_Y 0x208
#define mmCOMPUTE_NUM_THREAD_Z 0x209
#define mmCOMPUTE_PGM_LO       0x20C
#define mmCOMPUTE_PGM_HI       0x20D
#define mmCOMPUTE_PGM_RSRC1    0x212
#define mmCOMPUTE_PGM_RSRC2    0x213
#define mmCOMPUTE_USER_DATA_0  0x240
/* USER_DATA_N at 0x240 + N */

/* End-to-end compute dispatch test. Allocates a shader BO with a trivial
 * GCN3 program (s_endpgm), allocates an IB BO with SET_SH_REG packets +
 * DISPATCH_DIRECT, submits on COMPUTE ring, waits for completion. The
 * backend's dispatch decoder should see and log the shader VA + dims. */
static void probe_compute_dispatch(int fd, uint32_t ctx_id)
{
    printf("[amdgpu] --- compute dispatch ---\n");

    const uint64_t va_shader = 0x80000;
    const uint64_t va_ib     = 0xA0000;

    uint32_t sh_handle = 0, ib_handle = 0;
    uint64_t sh_off = 0, ib_off = 0;
    if (alloc_mapped_bo(fd, va_shader, &sh_handle, &sh_off, "shader") < 0) return;
    if (alloc_mapped_bo(fd, va_ib,     &ib_handle, &ib_off, "dispatch_ib") < 0) return;

    void *sh_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, sh_off);
    void *ib_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, ib_off);
    if (sh_cpu == MAP_FAILED || ib_cpu == MAP_FAILED) {
        fprintf(stderr, "[amdgpu] compute dispatch mmap failed errno=%d\n", errno);
        g_fail++;
        return;
    }
    g_pass++;

    /* GCN3 s_endpgm. Padding rest of page with NOPs (0xBF800000 = s_nop 0). */
    uint32_t *shader = (uint32_t *)sh_cpu;
    shader[0] = 0xBF810000u;  /* s_endpgm */
    for (int i = 1; i < 1024; i++) shader[i] = 0xBF800000u;  /* s_nop 0 */
    msync(sh_cpu, 4096, MS_SYNC);

    /* Build the IB. */
    uint32_t *ib = (uint32_t *)ib_cpu;
    int i = 0;
    /* SET_SH_REG: PGM_LO + PGM_HI consecutively (count=2 → header count=2) */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_PGM_LO;
    ib[i++] = (uint32_t)(va_shader >> 8) & 0xFFFFFFFFu; /* PGM_LO */
    ib[i++] = (uint32_t)(va_shader >> 40) & 0xFFu;      /* PGM_HI */
    /* SET_SH_REG: RSRC1 + RSRC2 */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_PGM_RSRC1;
    ib[i++] = 0x00000040u; /* VGPRS=4 (i.e. 1 block of 4), SGPRS=0 */
    ib[i++] = 0x00000092u; /* USER_SGPR=2, TGID_X_EN, LDS=0 */
    /* SET_SH_REG: NUM_THREAD_X/Y/Z */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 3);
    ib[i++] = mmCOMPUTE_NUM_THREAD_X;
    ib[i++] = 1; /* X */
    ib[i++] = 1; /* Y */
    ib[i++] = 1; /* Z */
    /* DISPATCH_DIRECT: 1x1x1 grid */
    ib[i++] = PACKET3_HEADER(PACKET3_DISPATCH_DIRECT, 3);
    ib[i++] = 1; /* dim X */
    ib[i++] = 1; /* dim Y */
    ib[i++] = 1; /* dim Z */
    ib[i++] = 0x00000001u; /* DISPATCH_INITIATOR.COMPUTE_SHADER_EN */
    __u32 ib_dws = (__u32)i;
    msync(ib_cpu, 4096, MS_SYNC);
    printf("[amdgpu] compute IB built dws=%u shader_va=0x%llx ib_va=0x%llx\n",
           ib_dws, (unsigned long long)va_shader, (unsigned long long)va_ib);

    /* BO list with shader + IB so both are resident */
    struct drm_amdgpu_bo_list_entry entries[2] = {0};
    entries[0].bo_handle = ib_handle;
    entries[1].bo_handle = sh_handle;
    union drm_amdgpu_bo_list bl;
    memset(&bl, 0, sizeof(bl));
    bl.in.operation = AMDGPU_BO_LIST_OP_CREATE;
    bl.in.bo_number = 2;
    bl.in.bo_info_size = sizeof(entries[0]);
    bl.in.bo_info_ptr = (uintptr_t)entries;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_BO_LIST, &bl, "DISPATCH_BO_LIST") < 0)
        goto out;

    struct drm_amdgpu_cs_chunk_ib ib_chunk;
    memset(&ib_chunk, 0, sizeof(ib_chunk));
    ib_chunk.va_start = va_ib;
    ib_chunk.ib_bytes = ib_dws * 4;
    ib_chunk.ip_type = AMDGPU_HW_IP_COMPUTE;

    struct drm_amdgpu_cs_chunk chunk;
    memset(&chunk, 0, sizeof(chunk));
    chunk.chunk_id = AMDGPU_CHUNK_ID_IB;
    chunk.length_dw = sizeof(ib_chunk) / 4;
    chunk.chunk_data = (uintptr_t)&ib_chunk;
    uint64_t chunk_ptrs[1] = { (uintptr_t)&chunk };

    union drm_amdgpu_cs cs;
    memset(&cs, 0, sizeof(cs));
    cs.in.ctx_id = ctx_id;
    cs.in.bo_list_handle = bl.out.list_handle;
    cs.in.num_chunks = 1;
    cs.in.chunks = (uintptr_t)chunk_ptrs;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_CS, &cs, "DISPATCH_CS_SUBMIT") < 0)
        goto out;
    printf("[amdgpu] DISPATCH_CS_SUBMIT rc=0 fence=0x%llx\n",
           (unsigned long long)cs.out.handle);

    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    uint64_t deadline = (uint64_t)ts.tv_sec * 1000000000ull
                       + (uint64_t)ts.tv_nsec + 5000000000ull;
    union drm_amdgpu_wait_cs wcs;
    memset(&wcs, 0, sizeof(wcs));
    wcs.in.handle = cs.out.handle;
    wcs.in.timeout = deadline;
    wcs.in.ip_type = AMDGPU_HW_IP_COMPUTE;
    wcs.in.ctx_id = ctx_id;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_WAIT_CS, &wcs, "DISPATCH_CS_WAIT") < 0)
        goto out;
    printf("[amdgpu] DISPATCH_CS_WAIT rc=0 status=%llu (%s)\n",
           (unsigned long long)wcs.out.status,
           wcs.out.status == 0 ? "completed" : "still-busy");

out:
    munmap(sh_cpu, 4096);
    munmap(ib_cpu, 4096);
}

/* Like probe_compute_dispatch but additionally allocates a kernarg buffer
 * and points USER_DATA[0:1] (the standard kernarg-pointer pair on gfx_v8)
 * at it. Writes a magic value to the kernarg buffer so an external ISA
 * emulator could distinguish it. Validates that the backend's dispatch
 * dump captures non-zero user_data values. */
static void probe_compute_dispatch_kernarg(int fd, uint32_t ctx_id)
{
    printf("[amdgpu] --- compute dispatch with kernarg ---\n");

    /* Use different VAs from probe_compute_dispatch so the per-VM mappings
     * don't collide with the earlier dispatch's still-live ranges. */
    const uint64_t va_shader  = 0x200000;
    const uint64_t va_ib      = 0x220000;
    const uint64_t va_kernarg = 0x240000;

    uint32_t sh_handle = 0, ib_handle = 0, ka_handle = 0;
    uint64_t sh_off = 0, ib_off = 0, ka_off = 0;
    if (alloc_mapped_bo(fd, va_shader,  &sh_handle, &sh_off, "kshader") < 0) return;
    if (alloc_mapped_bo(fd, va_ib,      &ib_handle, &ib_off, "kib") < 0) return;
    if (alloc_mapped_bo(fd, va_kernarg, &ka_handle, &ka_off, "karg") < 0) return;

    void *sh_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, sh_off);
    void *ib_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, ib_off);
    void *ka_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, ka_off);
    if (sh_cpu == MAP_FAILED || ib_cpu == MAP_FAILED || ka_cpu == MAP_FAILED) {
        fprintf(stderr, "[amdgpu] kernarg mmap failed errno=%d\n", errno);
        g_fail++;
        return;
    }
    g_pass++;

    /* Shader: minimal s_endpgm with a recognizable preamble so the dump
     * captures something more than just s_nop padding. We're not actually
     * executing it; this is just to show the bytes flow. */
    uint32_t *shader = (uint32_t *)sh_cpu;
    shader[0] = 0xC2002400u;  /* s_load_dwordx2 s[0:1], s[0:1], 0 -- read kernarg */
    shader[1] = 0xBF8C007Fu;  /* s_waitcnt lgkmcnt(0) */
    shader[2] = 0xBF810000u;  /* s_endpgm */
    for (int i = 3; i < 1024; i++) shader[i] = 0xBF800000u;
    msync(sh_cpu, 4096, MS_SYNC);

    /* Kernarg buffer: write a magic so a future emulator can recognize it. */
    uint32_t *karg = (uint32_t *)ka_cpu;
    karg[0] = 0xDEADBEEFu;
    karg[1] = 0xCAFEBABEu;
    memset(karg + 2, 0, 4088);
    msync(ka_cpu, 4096, MS_SYNC);

    uint32_t *ib = (uint32_t *)ib_cpu;
    int i = 0;
    /* SET_SH_REG: PGM_LO + PGM_HI */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_PGM_LO;
    ib[i++] = (uint32_t)(va_shader >> 8) & 0xFFFFFFFFu;
    ib[i++] = (uint32_t)(va_shader >> 40) & 0xFFu;
    /* SET_SH_REG: RSRC1 + RSRC2 */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_PGM_RSRC1;
    ib[i++] = 0x000000C0u; /* VGPRS=4, SGPRS=2 (enough for USER_DATA[0:1]) */
    ib[i++] = 0x00000092u;
    /* SET_SH_REG: USER_DATA[0:1] = kernarg VA */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_USER_DATA_0;
    ib[i++] = (uint32_t)(va_kernarg & 0xFFFFFFFFu);
    ib[i++] = (uint32_t)(va_kernarg >> 32);
    /* SET_SH_REG: NUM_THREAD_X/Y/Z */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 3);
    ib[i++] = mmCOMPUTE_NUM_THREAD_X;
    ib[i++] = 1;
    ib[i++] = 1;
    ib[i++] = 1;
    /* DISPATCH_DIRECT 1x1x1 */
    ib[i++] = PACKET3_HEADER(PACKET3_DISPATCH_DIRECT, 3);
    ib[i++] = 1;
    ib[i++] = 1;
    ib[i++] = 1;
    ib[i++] = 0x00000001u;
    __u32 ib_dws = (__u32)i;
    msync(ib_cpu, 4096, MS_SYNC);
    printf("[amdgpu] kernarg IB built dws=%u shader_va=0x%llx kernarg_va=0x%llx\n",
           ib_dws, (unsigned long long)va_shader, (unsigned long long)va_kernarg);

    struct drm_amdgpu_bo_list_entry entries[3] = {0};
    entries[0].bo_handle = ib_handle;
    entries[1].bo_handle = sh_handle;
    entries[2].bo_handle = ka_handle;
    union drm_amdgpu_bo_list bl;
    memset(&bl, 0, sizeof(bl));
    bl.in.operation = AMDGPU_BO_LIST_OP_CREATE;
    bl.in.bo_number = 3;
    bl.in.bo_info_size = sizeof(entries[0]);
    bl.in.bo_info_ptr = (uintptr_t)entries;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_BO_LIST, &bl, "KARG_DISPATCH_BO_LIST") < 0)
        goto out;

    struct drm_amdgpu_cs_chunk_ib ib_chunk;
    memset(&ib_chunk, 0, sizeof(ib_chunk));
    ib_chunk.va_start = va_ib;
    ib_chunk.ib_bytes = ib_dws * 4;
    ib_chunk.ip_type = AMDGPU_HW_IP_COMPUTE;
    struct drm_amdgpu_cs_chunk chunk;
    memset(&chunk, 0, sizeof(chunk));
    chunk.chunk_id = AMDGPU_CHUNK_ID_IB;
    chunk.length_dw = sizeof(ib_chunk) / 4;
    chunk.chunk_data = (uintptr_t)&ib_chunk;
    uint64_t chunk_ptrs[1] = { (uintptr_t)&chunk };

    union drm_amdgpu_cs cs;
    memset(&cs, 0, sizeof(cs));
    cs.in.ctx_id = ctx_id;
    cs.in.bo_list_handle = bl.out.list_handle;
    cs.in.num_chunks = 1;
    cs.in.chunks = (uintptr_t)chunk_ptrs;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_CS, &cs, "KARG_DISPATCH_CS_SUBMIT") < 0)
        goto out;
    printf("[amdgpu] KARG_DISPATCH_CS_SUBMIT rc=0 fence=0x%llx\n",
           (unsigned long long)cs.out.handle);

    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    uint64_t deadline = (uint64_t)ts.tv_sec * 1000000000ull
                       + (uint64_t)ts.tv_nsec + 5000000000ull;
    union drm_amdgpu_wait_cs wcs;
    memset(&wcs, 0, sizeof(wcs));
    wcs.in.handle = cs.out.handle;
    wcs.in.timeout = deadline;
    wcs.in.ip_type = AMDGPU_HW_IP_COMPUTE;
    wcs.in.ctx_id = ctx_id;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_WAIT_CS, &wcs, "KARG_DISPATCH_CS_WAIT") < 0)
        goto out;
    printf("[amdgpu] KARG_DISPATCH_CS_WAIT rc=0 status=%llu\n",
           (unsigned long long)wcs.out.status);

out:
    munmap(sh_cpu, 4096);
    munmap(ib_cpu, 4096);
    munmap(ka_cpu, 4096);
}

/* Two DISPATCH_DIRECT packets in a single IB, with different grids and
 * different USER_DATA between them. Verifies the backend's dispatch-state
 * snapshot is correct per-dispatch and that the PM4 parser handles multiple
 * dispatches without state bleed. Each dispatch produces its own dispatch
 * dump if dump-dir is enabled. */
static void probe_compute_dispatch_multi(int fd, uint32_t ctx_id)
{
    printf("[amdgpu] --- compute dispatch (two in one IB) ---\n");
    /* Above the SDMA stress test's BOs (which span up to 0x500000+1MB). */
    const uint64_t va_shader_a = 0x800000;
    const uint64_t va_shader_b = 0x820000;
    const uint64_t va_ib       = 0x840000;
    const uint64_t va_karg_a   = 0x860000;
    const uint64_t va_karg_b   = 0x880000;

    uint32_t sa = 0, sb = 0, ib_h = 0, ka_h = 0, kb_h = 0;
    uint64_t sa_off, sb_off, ib_off, ka_off, kb_off;
    if (alloc_mapped_bo(fd, va_shader_a, &sa,   &sa_off, "msh_a") < 0) return;
    if (alloc_mapped_bo(fd, va_shader_b, &sb,   &sb_off, "msh_b") < 0) return;
    if (alloc_mapped_bo(fd, va_ib,       &ib_h, &ib_off, "mib")   < 0) return;
    if (alloc_mapped_bo(fd, va_karg_a,   &ka_h, &ka_off, "mka_a") < 0) return;
    if (alloc_mapped_bo(fd, va_karg_b,   &kb_h, &kb_off, "mka_b") < 0) return;

    void *sa_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, sa_off);
    void *sb_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, sb_off);
    void *ib_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, ib_off);
    void *ka_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, ka_off);
    void *kb_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, kb_off);
    if (sa_cpu == MAP_FAILED || sb_cpu == MAP_FAILED || ib_cpu == MAP_FAILED
        || ka_cpu == MAP_FAILED || kb_cpu == MAP_FAILED) {
        fprintf(stderr, "[amdgpu] multi-dispatch mmap failed errno=%d\n", errno);
        g_fail++;
        return;
    }
    g_pass++;

    /* Two different shader bodies — distinguishable by their first dword. */
    uint32_t *shA = (uint32_t *)sa_cpu;
    shA[0] = 0xC2002400u; /* s_load_dwordx2 s[0:1], s[0:1], 0 */
    shA[1] = 0xBF8C007Fu; /* s_waitcnt */
    shA[2] = 0xBF810000u; /* s_endpgm */
    for (int i = 3; i < 1024; i++) shA[i] = 0xBF800000u;
    uint32_t *shB = (uint32_t *)sb_cpu;
    shB[0] = 0xBF800001u; /* s_nop 1  -- distinguishable */
    shB[1] = 0xBF810000u; /* s_endpgm */
    for (int i = 2; i < 1024; i++) shB[i] = 0xBF800000u;
    /* Different magic bytes in each kernarg so dumps are distinguishable. */
    uint32_t *ka = (uint32_t *)ka_cpu;
    ka[0] = 0xAA11BB22u;
    ka[1] = 0xCC33DD44u;
    memset(ka + 2, 0, 4088);
    uint32_t *kb = (uint32_t *)kb_cpu;
    kb[0] = 0x11111111u;
    kb[1] = 0x22222222u;
    memset(kb + 2, 0, 4088);
    msync(sa_cpu, 4096, MS_SYNC);
    msync(sb_cpu, 4096, MS_SYNC);
    msync(ka_cpu, 4096, MS_SYNC);
    msync(kb_cpu, 4096, MS_SYNC);

    uint32_t *ib = (uint32_t *)ib_cpu;
    int i = 0;

    /* --- Dispatch A: 2x1x1 grid, shader A, kernarg A --- */
    /* PGM_LO/HI for shader A */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_PGM_LO;
    ib[i++] = (uint32_t)(va_shader_a >> 8);
    ib[i++] = (uint32_t)(va_shader_a >> 40);
    /* RSRC1/2 */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_PGM_RSRC1;
    ib[i++] = 0x000000C0u;
    ib[i++] = 0x00000092u;
    /* USER_DATA[0:1] = kernarg A VA */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_USER_DATA_0;
    ib[i++] = (uint32_t)(va_karg_a & 0xFFFFFFFFu);
    ib[i++] = (uint32_t)(va_karg_a >> 32);
    /* NUM_THREAD_X/Y/Z */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 3);
    ib[i++] = mmCOMPUTE_NUM_THREAD_X;
    ib[i++] = 4; ib[i++] = 1; ib[i++] = 1;
    /* DISPATCH_DIRECT 2x1x1 */
    ib[i++] = PACKET3_HEADER(PACKET3_DISPATCH_DIRECT, 3);
    ib[i++] = 2; ib[i++] = 1; ib[i++] = 1;
    ib[i++] = 0x00000001u;

    /* --- Dispatch B: 1x2x1 grid, shader B, kernarg B --- */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_PGM_LO;
    ib[i++] = (uint32_t)(va_shader_b >> 8);
    ib[i++] = (uint32_t)(va_shader_b >> 40);
    /* USER_DATA[0:1] = kernarg B VA */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 2);
    ib[i++] = mmCOMPUTE_USER_DATA_0;
    ib[i++] = (uint32_t)(va_karg_b & 0xFFFFFFFFu);
    ib[i++] = (uint32_t)(va_karg_b >> 32);
    /* NUM_THREAD_X/Y/Z — different threadgroup */
    ib[i++] = PACKET3_HEADER(PACKET3_SET_SH_REG, 3);
    ib[i++] = mmCOMPUTE_NUM_THREAD_X;
    ib[i++] = 8; ib[i++] = 1; ib[i++] = 1;
    /* DISPATCH_DIRECT 1x2x1 */
    ib[i++] = PACKET3_HEADER(PACKET3_DISPATCH_DIRECT, 3);
    ib[i++] = 1; ib[i++] = 2; ib[i++] = 1;
    ib[i++] = 0x00000001u;

    __u32 ib_dws = (__u32)i;
    msync(ib_cpu, 4096, MS_SYNC);
    printf("[amdgpu] multi-dispatch IB built dws=%u (two dispatches)\n", ib_dws);

    struct drm_amdgpu_bo_list_entry entries[5] = {0};
    entries[0].bo_handle = ib_h;
    entries[1].bo_handle = sa;
    entries[2].bo_handle = sb;
    entries[3].bo_handle = ka_h;
    entries[4].bo_handle = kb_h;
    union drm_amdgpu_bo_list bl;
    memset(&bl, 0, sizeof(bl));
    bl.in.operation = AMDGPU_BO_LIST_OP_CREATE;
    bl.in.bo_number = 5;
    bl.in.bo_info_size = sizeof(entries[0]);
    bl.in.bo_info_ptr = (uintptr_t)entries;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_BO_LIST, &bl, "MULTI_DISPATCH_BO_LIST") < 0)
        goto out;

    struct drm_amdgpu_cs_chunk_ib ib_chunk;
    memset(&ib_chunk, 0, sizeof(ib_chunk));
    ib_chunk.va_start = va_ib;
    ib_chunk.ib_bytes = ib_dws * 4;
    ib_chunk.ip_type = AMDGPU_HW_IP_COMPUTE;
    struct drm_amdgpu_cs_chunk chunk;
    memset(&chunk, 0, sizeof(chunk));
    chunk.chunk_id = AMDGPU_CHUNK_ID_IB;
    chunk.length_dw = sizeof(ib_chunk) / 4;
    chunk.chunk_data = (uintptr_t)&ib_chunk;
    uint64_t chunk_ptrs[1] = { (uintptr_t)&chunk };

    union drm_amdgpu_cs cs;
    memset(&cs, 0, sizeof(cs));
    cs.in.ctx_id = ctx_id;
    cs.in.bo_list_handle = bl.out.list_handle;
    cs.in.num_chunks = 1;
    cs.in.chunks = (uintptr_t)chunk_ptrs;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_CS, &cs, "MULTI_DISPATCH_CS_SUBMIT") < 0)
        goto out;
    printf("[amdgpu] MULTI_DISPATCH_CS_SUBMIT rc=0 fence=0x%llx\n",
           (unsigned long long)cs.out.handle);

    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    uint64_t deadline = (uint64_t)ts.tv_sec * 1000000000ull
                       + (uint64_t)ts.tv_nsec + 5000000000ull;
    union drm_amdgpu_wait_cs wcs;
    memset(&wcs, 0, sizeof(wcs));
    wcs.in.handle = cs.out.handle;
    wcs.in.timeout = deadline;
    wcs.in.ip_type = AMDGPU_HW_IP_COMPUTE;
    wcs.in.ctx_id = ctx_id;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_WAIT_CS, &wcs, "MULTI_DISPATCH_CS_WAIT") < 0)
        goto out;
    printf("[amdgpu] MULTI_DISPATCH_CS_WAIT rc=0 status=%llu\n",
           (unsigned long long)wcs.out.status);

out:
    munmap(sa_cpu, 4096);
    munmap(sb_cpu, 4096);
    munmap(ib_cpu, 4096);
    munmap(ka_cpu, 4096);
    munmap(kb_cpu, 4096);
}

/* Allocate a 4K GTT BO mapped at the given GPU VA, return CPU mmap pointer +
 * handle (caller owns and must unmap/close). */
static int alloc_mapped_bo(int fd, uint64_t va, uint32_t *out_handle,
                           uint64_t *out_mmap_offset, const char *label)
{
    union drm_amdgpu_gem_create gc;
    memset(&gc, 0, sizeof(gc));
    gc.in.bo_size = 4096;
    gc.in.alignment = 4096;
    gc.in.domains = AMDGPU_GEM_DOMAIN_GTT;
    char l[64];
    snprintf(l, sizeof(l), "ALLOC_BO_%s_CREATE", label);
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_CREATE, &gc, l) < 0)
        return -1;
    uint32_t handle = gc.out.handle;

    struct drm_amdgpu_gem_va va_op;
    memset(&va_op, 0, sizeof(va_op));
    va_op.handle = handle;
    va_op.operation = AMDGPU_VA_OP_MAP;
    va_op.flags = AMDGPU_VM_PAGE_READABLE | AMDGPU_VM_PAGE_WRITEABLE | AMDGPU_VM_PAGE_EXECUTABLE;
    va_op.va_address = va;
    va_op.offset_in_bo = 0;
    va_op.map_size = 4096;
    snprintf(l, sizeof(l), "ALLOC_BO_%s_VA_MAP", label);
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_VA, &va_op, l) < 0)
        return -1;

    union drm_amdgpu_gem_mmap gm;
    memset(&gm, 0, sizeof(gm));
    gm.in.handle = handle;
    snprintf(l, sizeof(l), "ALLOC_BO_%s_MMAP", label);
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_MMAP, &gm, l) < 0)
        return -1;

    *out_handle = handle;
    *out_mmap_offset = gm.out.addr_ptr;
    return 0;
}

/* Submit a real SDMA copy: src BO → dst BO. Verify the dst contents match
 * what we wrote into src. This is the first test that the emulated GPU
 * actually MOVES data, not just executes no-op packets. */
static void probe_sdma_real_copy(int fd, uint32_t ctx_id)
{
    printf("[amdgpu] --- SDMA real memory copy ---\n");

    const uint64_t va_src = 0x40000;
    const uint64_t va_dst = 0x50000;
    const uint64_t va_ib  = 0x60000;
    const uint32_t copy_bytes = 64;

    uint32_t src_handle = 0, dst_handle = 0, ib_handle = 0;
    uint64_t src_off = 0, dst_off = 0, ib_off = 0;

    if (alloc_mapped_bo(fd, va_src, &src_handle, &src_off, "src") < 0) return;
    if (alloc_mapped_bo(fd, va_dst, &dst_handle, &dst_off, "dst") < 0) return;
    if (alloc_mapped_bo(fd, va_ib,  &ib_handle,  &ib_off,  "ib")  < 0) return;

    /* Fill src with magic */
    void *src_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, src_off);
    void *dst_cpu = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, dst_off);
    void *ib_cpu  = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, ib_off);
    if (src_cpu == MAP_FAILED || dst_cpu == MAP_FAILED || ib_cpu == MAP_FAILED) {
        fprintf(stderr, "[amdgpu] SDMA mmap failed errno=%d\n", errno);
        g_fail++;
        return;
    }
    g_pass++;
    static const char magic[] = "FSC-SDMA-COPY-MAGIC-2026-AMD\n";
    memset(src_cpu, 0, 4096);
    memcpy(src_cpu, magic, sizeof(magic));
    memset(dst_cpu, 0xAB, 4096);
    msync(src_cpu, 4096, MS_SYNC);
    msync(dst_cpu, 4096, MS_SYNC);

    /* Build SDMA COPY_LINEAR packet (7 dwords).
     * sdma_v3 format: header(op=1,sub_op=0), count(bytes-1), parameter, src_lo, src_hi, dst_lo, dst_hi. */
    uint32_t *ib = (uint32_t *)ib_cpu;
    ib[0] = 0x00000001u;            /* op=1 (COPY), sub_op=0 (LINEAR) */
    ib[1] = copy_bytes - 1;         /* byte count minus 1 */
    ib[2] = 0;
    ib[3] = (uint32_t)(va_src & 0xFFFFFFFFu);
    ib[4] = (uint32_t)(va_src >> 32);
    ib[5] = (uint32_t)(va_dst & 0xFFFFFFFFu);
    ib[6] = (uint32_t)(va_dst >> 32);
    msync(ib_cpu, 4096, MS_SYNC);

    /* BO_LIST including all three BOs */
    struct drm_amdgpu_bo_list_entry entries[3] = {0};
    entries[0].bo_handle = ib_handle;
    entries[1].bo_handle = src_handle;
    entries[2].bo_handle = dst_handle;
    union drm_amdgpu_bo_list bl;
    memset(&bl, 0, sizeof(bl));
    bl.in.operation = AMDGPU_BO_LIST_OP_CREATE;
    bl.in.bo_number = 3;
    bl.in.bo_info_size = sizeof(entries[0]);
    bl.in.bo_info_ptr = (uintptr_t)entries;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_BO_LIST, &bl, "SDMA_COPY_BO_LIST") < 0)
        goto out;

    /* CS chunk pointing at our SDMA IB */
    struct drm_amdgpu_cs_chunk_ib ib_chunk;
    memset(&ib_chunk, 0, sizeof(ib_chunk));
    ib_chunk.va_start = va_ib;
    ib_chunk.ib_bytes = 7 * 4;
    ib_chunk.ip_type = AMDGPU_HW_IP_DMA;

    struct drm_amdgpu_cs_chunk chunk;
    memset(&chunk, 0, sizeof(chunk));
    chunk.chunk_id = AMDGPU_CHUNK_ID_IB;
    chunk.length_dw = sizeof(ib_chunk) / 4;
    chunk.chunk_data = (uintptr_t)&ib_chunk;
    uint64_t chunk_ptrs[1] = { (uintptr_t)&chunk };

    union drm_amdgpu_cs cs;
    memset(&cs, 0, sizeof(cs));
    cs.in.ctx_id = ctx_id;
    cs.in.bo_list_handle = bl.out.list_handle;
    cs.in.num_chunks = 1;
    cs.in.chunks = (uintptr_t)chunk_ptrs;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_CS, &cs, "SDMA_COPY_CS_SUBMIT") < 0)
        goto out;
    printf("[amdgpu] SDMA_COPY_CS_SUBMIT rc=0 fence=0x%llx\n",
           (unsigned long long)cs.out.handle);

    /* Wait with absolute deadline */
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    uint64_t deadline = (uint64_t)ts.tv_sec * 1000000000ull
                       + (uint64_t)ts.tv_nsec + 5000000000ull;
    union drm_amdgpu_wait_cs wcs;
    memset(&wcs, 0, sizeof(wcs));
    wcs.in.handle = cs.out.handle;
    wcs.in.timeout = deadline;
    wcs.in.ip_type = AMDGPU_HW_IP_DMA;
    wcs.in.ctx_id = ctx_id;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_WAIT_CS, &wcs, "SDMA_COPY_CS_WAIT") < 0)
        goto out;
    printf("[amdgpu] SDMA_COPY_CS_WAIT rc=0 status=%llu\n",
           (unsigned long long)wcs.out.status);

    /* Verify dst contents */
    if (wcs.out.status == 0) {
        /* The GTT BO is shared between CPU and GPU; CPU read should see the
         * SDMA's writes (which went through the same physical pages). */
        const char *back = (const char *)dst_cpu;
        if (memcmp(back, magic, sizeof(magic)) == 0) {
            printf("[amdgpu] SDMA_COPY VERIFY rc=0 match (%u bytes)\n", copy_bytes);
            g_pass++;
        } else {
            char preview[80] = {0};
            for (size_t i = 0; i < sizeof(preview) - 1 && i < 64; i++) {
                preview[i] = (back[i] >= 0x20 && back[i] < 0x7F) ? back[i] : '.';
            }
            printf("[amdgpu] SDMA_COPY VERIFY rc=-1 mismatch first=\"%s\"\n", preview);
            g_fail++;
        }
    }

out:
    munmap(src_cpu, 4096);
    munmap(dst_cpu, 4096);
    munmap(ib_cpu, 4096);
}

/* Stress test: SDMA copy of a full 1 MB BO (256 4K pages). Validates that
 * the VM walker and DMA paths hold up under multi-page contiguous transfers.
 * Mirrors probe_sdma_real_copy but with much larger BOs. */
static int alloc_mapped_bo_size(int fd, uint64_t va, uint32_t size,
                                uint32_t *out_handle,
                                uint64_t *out_mmap_offset,
                                const char *label)
{
    union drm_amdgpu_gem_create gc;
    memset(&gc, 0, sizeof(gc));
    gc.in.bo_size = size;
    gc.in.alignment = 4096;
    gc.in.domains = AMDGPU_GEM_DOMAIN_GTT;
    char l[64];
    snprintf(l, sizeof(l), "STRESS_%s_CREATE", label);
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_CREATE, &gc, l) < 0)
        return -1;
    *out_handle = gc.out.handle;

    struct drm_amdgpu_gem_va va_op;
    memset(&va_op, 0, sizeof(va_op));
    va_op.handle = *out_handle;
    va_op.operation = AMDGPU_VA_OP_MAP;
    va_op.flags = AMDGPU_VM_PAGE_READABLE | AMDGPU_VM_PAGE_WRITEABLE | AMDGPU_VM_PAGE_EXECUTABLE;
    va_op.va_address = va;
    va_op.offset_in_bo = 0;
    va_op.map_size = size;
    snprintf(l, sizeof(l), "STRESS_%s_VA_MAP", label);
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_VA, &va_op, l) < 0)
        return -1;

    union drm_amdgpu_gem_mmap gm;
    memset(&gm, 0, sizeof(gm));
    gm.in.handle = *out_handle;
    snprintf(l, sizeof(l), "STRESS_%s_MMAP", label);
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_MMAP, &gm, l) < 0)
        return -1;
    *out_mmap_offset = gm.out.addr_ptr;
    return 0;
}

static void probe_sdma_stress_copy(int fd, uint32_t ctx_id)
{
    printf("[amdgpu] --- SDMA stress copy (1 MB) ---\n");
    const uint32_t copy_bytes = 1024 * 1024;
    const uint64_t va_src = 0x100000;
    const uint64_t va_dst = 0x300000;
    const uint64_t va_ib  = 0x500000;

    uint32_t src_handle = 0, dst_handle = 0, ib_handle = 0;
    uint64_t src_off = 0, dst_off = 0, ib_off = 0;
    if (alloc_mapped_bo_size(fd, va_src, copy_bytes, &src_handle, &src_off, "src") < 0) return;
    if (alloc_mapped_bo_size(fd, va_dst, copy_bytes, &dst_handle, &dst_off, "dst") < 0) return;
    if (alloc_mapped_bo_size(fd, va_ib, 4096, &ib_handle, &ib_off, "ib") < 0) return;

    void *src_cpu = mmap(NULL, copy_bytes, PROT_READ | PROT_WRITE, MAP_SHARED, fd, src_off);
    void *dst_cpu = mmap(NULL, copy_bytes, PROT_READ | PROT_WRITE, MAP_SHARED, fd, dst_off);
    void *ib_cpu  = mmap(NULL, 4096,        PROT_READ | PROT_WRITE, MAP_SHARED, fd, ib_off);
    if (src_cpu == MAP_FAILED || dst_cpu == MAP_FAILED || ib_cpu == MAP_FAILED) {
        fprintf(stderr, "[amdgpu] stress mmap failed errno=%d\n", errno);
        g_fail++;
        return;
    }
    g_pass++;

    /* Write a per-page sentinel so we can detect any page that doesn't
     * propagate. Page N's first 4 bytes are 0xDEAD0000 | N. */
    uint8_t *src_b = (uint8_t *)src_cpu;
    memset(src_b, 0x55, copy_bytes);
    for (uint32_t page = 0; page < copy_bytes / 4096; page++) {
        uint32_t magic = 0xDEAD0000 | page;
        memcpy(src_b + page * 4096, &magic, 4);
    }
    memset(dst_cpu, 0xAA, copy_bytes);
    msync(src_cpu, copy_bytes, MS_SYNC);
    msync(dst_cpu, copy_bytes, MS_SYNC);

    uint32_t *ib = (uint32_t *)ib_cpu;
    ib[0] = 0x00000001u;             /* SDMA COPY_LINEAR */
    ib[1] = copy_bytes - 1;          /* byte count minus 1 */
    ib[2] = 0;
    ib[3] = (uint32_t)(va_src & 0xFFFFFFFFu);
    ib[4] = (uint32_t)(va_src >> 32);
    ib[5] = (uint32_t)(va_dst & 0xFFFFFFFFu);
    ib[6] = (uint32_t)(va_dst >> 32);
    msync(ib_cpu, 4096, MS_SYNC);

    struct drm_amdgpu_bo_list_entry entries[3] = {0};
    entries[0].bo_handle = ib_handle;
    entries[1].bo_handle = src_handle;
    entries[2].bo_handle = dst_handle;
    union drm_amdgpu_bo_list bl;
    memset(&bl, 0, sizeof(bl));
    bl.in.operation = AMDGPU_BO_LIST_OP_CREATE;
    bl.in.bo_number = 3;
    bl.in.bo_info_size = sizeof(entries[0]);
    bl.in.bo_info_ptr = (uintptr_t)entries;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_BO_LIST, &bl, "STRESS_BO_LIST") < 0)
        goto out;

    struct drm_amdgpu_cs_chunk_ib ib_chunk;
    memset(&ib_chunk, 0, sizeof(ib_chunk));
    ib_chunk.va_start = va_ib;
    ib_chunk.ib_bytes = 7 * 4;
    ib_chunk.ip_type = AMDGPU_HW_IP_DMA;

    struct drm_amdgpu_cs_chunk chunk;
    memset(&chunk, 0, sizeof(chunk));
    chunk.chunk_id = AMDGPU_CHUNK_ID_IB;
    chunk.length_dw = sizeof(ib_chunk) / 4;
    chunk.chunk_data = (uintptr_t)&ib_chunk;
    uint64_t chunk_ptrs[1] = { (uintptr_t)&chunk };

    union drm_amdgpu_cs cs;
    memset(&cs, 0, sizeof(cs));
    cs.in.ctx_id = ctx_id;
    cs.in.bo_list_handle = bl.out.list_handle;
    cs.in.num_chunks = 1;
    cs.in.chunks = (uintptr_t)chunk_ptrs;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_CS, &cs, "STRESS_CS_SUBMIT") < 0)
        goto out;
    printf("[amdgpu] STRESS_CS_SUBMIT rc=0 fence=0x%llx bytes=%u\n",
           (unsigned long long)cs.out.handle, copy_bytes);

    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    uint64_t deadline = (uint64_t)ts.tv_sec * 1000000000ull
                       + (uint64_t)ts.tv_nsec + 10000000000ull;
    union drm_amdgpu_wait_cs wcs;
    memset(&wcs, 0, sizeof(wcs));
    wcs.in.handle = cs.out.handle;
    wcs.in.timeout = deadline;
    wcs.in.ip_type = AMDGPU_HW_IP_DMA;
    wcs.in.ctx_id = ctx_id;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_WAIT_CS, &wcs, "STRESS_CS_WAIT") < 0)
        goto out;

    /* Verify every page propagated correctly */
    uint32_t mismatches = 0;
    uint32_t first_mismatch_page = 0;
    uint32_t pages = copy_bytes / 4096;
    uint8_t *dst_b = (uint8_t *)dst_cpu;
    for (uint32_t page = 0; page < pages; page++) {
        uint32_t want = 0xDEAD0000 | page;
        uint32_t got;
        memcpy(&got, dst_b + page * 4096, 4);
        if (got != want) {
            if (mismatches == 0) first_mismatch_page = page;
            mismatches++;
        }
        /* Also verify the 0x55 fill in middle of page */
        if (dst_b[page * 4096 + 100] != 0x55) {
            if (mismatches == 0) first_mismatch_page = page;
            mismatches++;
        }
    }
    if (mismatches == 0) {
        printf("[amdgpu] STRESS_VERIFY rc=0 match (%u bytes / %u pages)\n",
               copy_bytes, pages);
        g_pass++;
    } else {
        printf("[amdgpu] STRESS_VERIFY rc=-1 mismatches=%u first_page=%u\n",
               mismatches, first_mismatch_page);
        g_fail++;
    }

out:
    munmap(src_cpu, copy_bytes);
    munmap(dst_cpu, copy_bytes);
    munmap(ib_cpu, 4096);
}

static void probe_render_node(const char *path)
{
    int fd = open_amdgpu_node(path);
    if (fd < 0) return;
    printf("[amdgpu] === render node %s ===\n", path);

    /* CTX alloc */
    union drm_amdgpu_ctx ctx;
    memset(&ctx, 0, sizeof(ctx));
    ctx.in.op = AMDGPU_CTX_OP_ALLOC_CTX;
    uint32_t ctx_id = 0;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_CTX, &ctx, "AMDGPU_CTX_ALLOC") == 0) {
        ctx_id = ctx.out.alloc.ctx_id;
        printf("[amdgpu] AMDGPU_CTX_ALLOC rc=0 ctx_id=%u\n", ctx_id);
    }

    /* GEM_CREATE in GTT (small, just to verify path) */
    union drm_amdgpu_gem_create gc;
    memset(&gc, 0, sizeof(gc));
    gc.in.bo_size = 4096;
    gc.in.alignment = 4096;
    gc.in.domains = AMDGPU_GEM_DOMAIN_GTT;
    gc.in.domain_flags = 0;
    uint32_t gem_handle = 0;
    if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_CREATE, &gc, "AMDGPU_GEM_CREATE_GTT") == 0) {
        gem_handle = gc.out.handle;
        printf("[amdgpu] AMDGPU_GEM_CREATE_GTT rc=0 handle=%u size=4096\n", gem_handle);
    }

    /* GEM_MMAP -> get mmap offset */
    if (gem_handle) {
        union drm_amdgpu_gem_mmap gm;
        memset(&gm, 0, sizeof(gm));
        gm.in.handle = gem_handle;
        if (try_ioctl(fd, DRM_IOCTL_AMDGPU_GEM_MMAP, &gm, "AMDGPU_GEM_MMAP") == 0) {
            printf("[amdgpu] AMDGPU_GEM_MMAP rc=0 offset=0x%llx\n",
                   (unsigned long long)gm.out.addr_ptr);
            void *m = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED,
                           fd, gm.out.addr_ptr);
            if (m == MAP_FAILED) {
                fprintf(stderr, "[amdgpu] mmap dumb rc=-1 errno=%d (%s)\n",
                        errno, strerror(errno));
                g_fail++;
            } else {
                ((volatile uint32_t *)m)[0] = 0xCAFEBABE;
                uint32_t back = ((volatile uint32_t *)m)[0];
                printf("[amdgpu] mmap rc=0 wrote=0xCAFEBABE readback=0x%08x\n", back);
                g_pass++;
                munmap(m, 4096);
            }
        }
    }

    if (ctx_id) {
        /* Distinct VAs per IP type — same BO would otherwise collide on
         * GEM_VA_MAP since amdgpu_vm tracks va ranges per-VM. */
        probe_cs_submission_ip(fd, ctx_id, AMDGPU_HW_IP_GFX,     "gfx",     0x10000);
        probe_cs_submission_ip(fd, ctx_id, AMDGPU_HW_IP_COMPUTE, "compute", 0x20000);
        probe_cs_submission_ip(fd, ctx_id, AMDGPU_HW_IP_DMA,     "dma",     0x30000);
        probe_sdma_real_copy(fd, ctx_id);
        probe_sdma_stress_copy(fd, ctx_id);
        probe_compute_dispatch(fd, ctx_id);
        probe_compute_dispatch_kernarg(fd, ctx_id);
        probe_compute_dispatch_multi(fd, ctx_id);
        memset(&ctx, 0, sizeof(ctx));
        ctx.in.op = AMDGPU_CTX_OP_FREE_CTX;
        ctx.in.ctx_id = ctx_id;
        try_ioctl(fd, DRM_IOCTL_AMDGPU_CTX, &ctx, "AMDGPU_CTX_FREE");
    }

    close(fd);
}

int main(int argc, char **argv)
{
    const char *card = argc > 1 ? argv[1] : "/dev/dri/card0";
    const char *render = argc > 2 ? argv[2] : "/dev/dri/renderD128";

    int fd = open_amdgpu_node(card);
    if (fd < 0) {
        printf("[amdgpu-probe] FAIL no_card\n");
        return 1;
    }

    printf("[amdgpu] === control node %s ===\n", card);
    probe_version(fd);
    probe_accel_working(fd);
    probe_dev_info(fd);
    probe_vram_gtt(fd);
    probe_memory(fd);
    probe_vbios_info(fd);
    probe_hw_ip(fd, AMDGPU_HW_IP_GFX);
    probe_hw_ip(fd, AMDGPU_HW_IP_COMPUTE);
    probe_hw_ip(fd, AMDGPU_HW_IP_DMA);
    probe_fw(fd, AMDGPU_INFO_FW_GFX_ME, 0);
    probe_fw(fd, AMDGPU_INFO_FW_GFX_PFP, 0);
    probe_fw(fd, AMDGPU_INFO_FW_GFX_CE, 0);
    probe_fw(fd, AMDGPU_INFO_FW_GFX_RLC, 0);
    probe_fw(fd, AMDGPU_INFO_FW_GFX_MEC, 0);
    probe_fw(fd, AMDGPU_INFO_FW_SDMA, 0);
    probe_fw(fd, AMDGPU_INFO_FW_GMC, 0);
    probe_fw(fd, AMDGPU_INFO_FW_SMC, 0);
    probe_read_mmr(fd);
    probe_sensors(fd);
    probe_misc_info(fd);
    probe_resources(fd);

    close(fd);

    probe_kfd();
    probe_render_node(render);

    printf("[amdgpu-probe] summary pass=%d fail=%d\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
