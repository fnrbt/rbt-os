/* POSIX dlopen/dlsym/dlclose/dlerror implementation over rbt_dl + rbt_dl_pal.
 *
 * Compiles cleanly both in freestanding ring-3 librbt_musl.a builds and on
 * host unit tests with -DRBT_PAL_HOST_MOCK.
 */
#include "rbt_musl_dl.h"

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

/* ELF64 header/program-header constants for contiguous RX+RW slot placement. */
#define MDL_EI_CLASS     4U
#define MDL_EI_DATA      5U
#define MDL_ELFCLASS64   2U
#define MDL_ELFDATA2LSB  1U
#define MDL_ET_DYN       3U
#define MDL_EM_X86_64    62U
#define MDL_PT_LOAD      1U
#define MDL_PF_X         1U
#define MDL_PF_W         2U
#define MDL_EHDR_SIZE    64U
#define MDL_PHDR_SIZE    56U

/* Sentinel handle returned for dlopen(NULL, ...) / matched by RTLD_DEFAULT. */
static uint8_t g_musl_dl_self_handle;

/* Process-global dynamic loader state (single-process ring-3 user process). */
static rbt_dl_pal_ctx_t     g_dl_pal;
static rbt_dl_ctx_t         g_dl_ctx;
static rbt_dl_ops_t         g_base_ops;
static rbt_dl_ops_t         g_wrap_ops;
static int                  g_dl_bound;
static bool                 g_dl_custom_dir;
static bool                 g_dl_use_so_arena;
static bool                 g_dl_has_err;
static char                 g_dl_err[RBT_DL_ERR_MAX];

/* Contiguous RX+RW slot reservation state (ring-3 rbt-os only). */
static uint8_t              g_so_slot_used[RBT_SO_SLOT_COUNT];
static uint64_t             g_pending_rx_hint;
static uint64_t             g_pending_rw_hint;
static int                  g_pending_slot = -1;

/* Default weak host symbol provider (overridden by host ELFs such as python3-dyn.elf). */
__attribute__((weak, noinline)) const rbt_dl_host_sym_t *rbt_musl_get_host_syms(size_t *out_count) {
    if (out_count != NULL) {
        *out_count = 0U;
    }
    return NULL;
}

/* --- Freestanding byte/string helpers --- */

static void mdl_zero(void *dst, size_t n) {
    uint8_t *p = (uint8_t *)dst;
    for (size_t i = 0U; i < n; i++) {
        p[i] = 0U;
    }
}

static size_t mdl_strnlen(const char *s, size_t max_len) {
    if (s == NULL) {
        return max_len;
    }
    size_t n = 0U;
    while (n < max_len && s[n] != '\0') {
        n++;
    }
    return n;
}

static bool mdl_streq(const char *a, const char *b) {
    if (a == NULL || b == NULL) {
        return false;
    }
    size_t i = 0U;
    while (a[i] != '\0' && b[i] != '\0') {
        if (a[i] != b[i]) {
            return false;
        }
        i++;
    }
    return a[i] == b[i];
}

static void mdl_copy(char *dst, const char *src, size_t n) {
    for (size_t i = 0U; i < n; i++) {
        dst[i] = src[i];
    }
}

static void mdl_set_err(const char *msg) {
    size_t i = 0U;
    if (msg != NULL) {
        while (msg[i] != '\0' && i + 1U < sizeof(g_dl_err)) {
            g_dl_err[i] = msg[i];
            i++;
        }
    }
    g_dl_err[i] = '\0';
    g_dl_has_err = true;
}

static void mdl_clear_err(void) {
    g_dl_has_err = false;
    g_dl_err[0] = '\0';
}

static uint16_t mdl_u16(const uint8_t *p) {
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8U));
}

static uint32_t mdl_u32(const uint8_t *p) {
    return ((uint32_t)p[0]) |
           ((uint32_t)p[1] << 8U) |
           ((uint32_t)p[2] << 16U) |
           ((uint32_t)p[3] << 24U);
}

static uint64_t mdl_u64(const uint8_t *p) {
    return ((uint64_t)mdl_u32(p)) | ((uint64_t)mdl_u32(p + 4U) << 32U);
}

static bool mdl_align_up_page(uint64_t v, uint64_t *out) {
    const uint64_t mask = (uint64_t)RBT_DL_PAGE_SIZE - 1ULL;
    if (v > UINT64_MAX - mask) {
        return false;
    }
    *out = (v + mask) & ~mask;
    return true;
}

static bool mdl_build_prefixed(const char *prefix, const char *rel,
                               char *out, size_t out_cap) {
    size_t plen = mdl_strnlen(prefix, out_cap);
    size_t rlen = mdl_strnlen(rel, RBT_DL_NAME_MAX);
    if (plen == 0U || rlen == 0U || rlen >= RBT_DL_NAME_MAX) {
        return false;
    }
    if (plen >= out_cap || rlen >= out_cap - plen) {
        return false;
    }
    mdl_copy(out, prefix, plen);
    mdl_copy(out + plen, rel, rlen);
    out[plen + rlen] = '\0';
    return true;
}

static bool mdl_has_prefix(const char *s, const char *prefix) {
    size_t i = 0U;
    while (prefix[i] != '\0') {
        if (s[i] != prefix[i]) {
            return false;
        }
        i++;
    }
    return true;
}

/* --- Contiguous RX+RW slot reservation for real -fPIC -shared .so images --- */

static void mdl_clear_pending_slot(void) {
    g_pending_rx_hint = 0ULL;
    g_pending_rw_hint = 0ULL;
    g_pending_slot = -1;
}

static void mdl_try_reserve_so_slot(uint64_t file_size, uint64_t handle) {
    mdl_clear_pending_slot();
    if (!g_dl_use_so_arena || file_size < MDL_EHDR_SIZE) {
        return;
    }

    uint8_t eh[MDL_EHDR_SIZE];
    if (g_base_ops.read_lib(g_base_ops.ctx, handle, 0ULL, eh, sizeof(eh)) != 0) {
        return;
    }
    if (eh[0] != 0x7fU || eh[1] != 'E' || eh[2] != 'L' || eh[3] != 'F' ||
        eh[MDL_EI_CLASS] != MDL_ELFCLASS64 || eh[MDL_EI_DATA] != MDL_ELFDATA2LSB) {
        return;
    }
    if (mdl_u16(eh + 16U) != MDL_ET_DYN || mdl_u16(eh + 18U) != MDL_EM_X86_64) {
        return;
    }
    uint64_t phoff = mdl_u64(eh + 32U);
    uint16_t phentsize = mdl_u16(eh + 54U);
    uint16_t phnum = mdl_u16(eh + 56U);
    if (phentsize != MDL_PHDR_SIZE || phnum == 0U || phnum > RBT_DL_MAX_PHDRS) {
        return;
    }
    if (phoff > file_size || (uint64_t)phnum * MDL_PHDR_SIZE > file_size - phoff) {
        return;
    }

    uint32_t load_count = 0U;
    bool has_rx = false;
    bool has_rw = false;
    uint64_t rx_start = 0ULL;
    uint64_t rw_start = 0ULL;
    uint64_t rw_end = 0ULL;

    for (uint16_t i = 0U; i < phnum; i++) {
        uint8_t ph[MDL_PHDR_SIZE];
        if (g_base_ops.read_lib(g_base_ops.ctx, handle,
                                phoff + (uint64_t)i * MDL_PHDR_SIZE,
                                ph, sizeof(ph)) != 0) {
            return;
        }
        if (mdl_u32(ph + 0U) != MDL_PT_LOAD) {
            continue;
        }
        uint32_t flags = mdl_u32(ph + 4U);
        uint64_t vaddr = mdl_u64(ph + 16U);
        uint64_t memsz = mdl_u64(ph + 40U);
        if (memsz == 0ULL) {
            continue;
        }
        if ((flags & (MDL_PF_W | MDL_PF_X)) == (MDL_PF_W | MDL_PF_X)) {
            return;
        }
        uint64_t vstart = vaddr & ~((uint64_t)RBT_DL_PAGE_SIZE - 1ULL);
        uint64_t vend = 0ULL;
        if (vaddr > UINT64_MAX - memsz || !mdl_align_up_page(vaddr + memsz, &vend)) {
            return;
        }
        load_count++;
        if ((flags & MDL_PF_X) != 0U) {
            if (has_rx) {
                return;
            }
            has_rx = true;
            rx_start = vstart;
        } else if ((flags & MDL_PF_W) != 0U) {
            if (has_rw) {
                return;
            }
            has_rw = true;
            rw_start = vstart;
            rw_end = vend;
        } else {
            return;
        }
    }

    if (load_count != 2U || !has_rx || !has_rw || rx_start >= rw_start) {
        return;
    }
    uint64_t span_rx = rw_start - rx_start;
    uint64_t rw_pages = (rw_end - rw_start) / (uint64_t)RBT_DL_PAGE_SIZE;
    if (span_rx == 0ULL || span_rx > RBT_SO_SLOT_RX_BYTES ||
        rw_pages == 0ULL || rw_pages > RBT_SO_SLOT_RW_PAGES) {
        return;
    }

    for (uint32_t s = 0U; s < RBT_SO_SLOT_COUNT; s++) {
        if (!g_so_slot_used[s]) {
            uint64_t boundary = RBT_SO_ARENA_BASE +
                                (uint64_t)s * RBT_SO_SLOT_STRIDE +
                                RBT_SO_SLOT_RX_BYTES;
            g_so_slot_used[s] = 1U;
            g_pending_slot = (int)s;
            g_pending_rx_hint = boundary - span_rx;
            g_pending_rw_hint = boundary;
            return;
        }
    }
}

/* --- Wrapped rbt_dl_ops_t callbacks --- */

static int mdl_op_open_lib(void *ctx, const char *soname,
                           uint64_t *out_size, uint64_t *out_handle) {
    (void)ctx;
    int rc = g_base_ops.open_lib(g_base_ops.ctx, soname, out_size, out_handle);
    if (rc != 0 && !g_dl_custom_dir && soname != NULL &&
        !mdl_has_prefix(soname, "pkg/") &&
        !mdl_has_prefix(soname, "usr/lib/")) {
        char cand[RBT_DL_NAME_MAX];
        if (mdl_build_prefixed("pkg/", soname, cand, sizeof(cand))) {
            rc = g_base_ops.open_lib(g_base_ops.ctx, cand, out_size, out_handle);
        }
        if (rc != 0 && mdl_build_prefixed("usr/lib/", soname, cand, sizeof(cand))) {
            rc = g_base_ops.open_lib(g_base_ops.ctx, cand, out_size, out_handle);
        }
    }
    if (rc == 0) {
        mdl_try_reserve_so_slot(*out_size, *out_handle);
    }
    return rc;
}

static int mdl_op_read_lib(void *ctx, uint64_t handle, uint64_t offset,
                           void *dst, size_t len) {
    (void)ctx;
    return g_base_ops.read_lib(g_base_ops.ctx, handle, offset, dst, len);
}

static int mdl_op_close_lib(void *ctx, uint64_t handle) {
    (void)ctx;
    return g_base_ops.close_lib(g_base_ops.ctx, handle);
}

static int mdl_op_alloc_dual_code(void *ctx, uint64_t page_count,
                                  uint64_t *out_region_id, uint64_t *out_rx_va) {
    (void)ctx;
#ifndef RBT_PAL_HOST_MOCK
    if (g_pending_rx_hint != 0ULL && g_dl_use_so_arena) {
        uint64_t rx_va = 0ULL;
        int64_t rid = rbt_pal_alloc_dual_code(g_pending_rx_hint,
                                              (size_t)page_count, &rx_va);
        g_pending_rx_hint = 0ULL;
        if (rid >= 0 && rx_va != 0ULL) {
            *out_region_id = (uint64_t)rid;
            *out_rx_va = rx_va;
            return RBT_DL_OK;
        }
        if (g_pending_slot >= 0) {
            g_so_slot_used[g_pending_slot] = 0U;
            mdl_clear_pending_slot();
        }
        return RBT_DL_ERR_NOMEM;
    }
#endif
    return g_base_ops.alloc_dual_code(g_base_ops.ctx, page_count, out_region_id, out_rx_va);
}

static int mdl_op_write_dual_code(void *ctx, uint64_t region_id, uint64_t offset,
                                  const void *src, size_t len) {
    (void)ctx;
    return g_base_ops.write_dual_code(g_base_ops.ctx, region_id, offset, src, len);
}

static int mdl_op_seal_code_rx(void *ctx, uint64_t region_id) {
    (void)ctx;
    int rc = g_base_ops.seal_code_rx(g_base_ops.ctx, region_id);
    if (rc == 0) {
        mdl_clear_pending_slot();
    }
    return rc;
}

static int mdl_op_alloc_data(void *ctx, uint64_t page_count, uint64_t *out_va) {
    (void)ctx;
#ifndef RBT_PAL_HOST_MOCK
    if (g_pending_rw_hint != 0ULL && g_dl_use_so_arena) {
        void *ptr = rbt_pal_alloc_pages(g_pending_rw_hint,
                                        (size_t)page_count,
                                        RBT_PROT_READWRITE);
        g_pending_rw_hint = 0ULL;
        if (ptr != NULL) {
            *out_va = (uint64_t)(uintptr_t)ptr;
            return RBT_DL_OK;
        }
        if (g_pending_slot >= 0) {
            g_so_slot_used[g_pending_slot] = 0U;
            mdl_clear_pending_slot();
        }
        return RBT_DL_ERR_NOMEM;
    }
#endif
    return g_base_ops.alloc_data(g_base_ops.ctx, page_count, out_va);
}

static int mdl_op_free_data(void *ctx, uint64_t va, uint64_t page_count) {
    (void)ctx;
    return g_base_ops.free_data(g_base_ops.ctx, va, page_count);
}

/* --- Public bind/reset API --- */

int rbt_musl_dl_bind(rbt_posix_ctx_t *posix,
                     const rbt_pal_backend_t *pal,
                     const rbt_dl_pal_mem_ops_t *mem,
                     const char *lib_dir) {
    if (posix == NULL) {
        return RBT_DL_ERR_INVAL;
    }
    bool custom_dir = (lib_dir != NULL && lib_dir[0] != '\0');
    const char *effective_dir = custom_dir ? lib_dir : "/";

    int rc = rbt_dl_pal_init(&g_dl_pal, posix, pal, mem, effective_dir);
    if (rc != RBT_DL_OK) {
        return rc;
    }

    g_base_ops = rbt_dl_pal_ops(&g_dl_pal);
    g_dl_custom_dir = custom_dir;
    g_dl_use_so_arena = (mem == NULL);

    mdl_zero(&g_wrap_ops, sizeof(g_wrap_ops));
    g_wrap_ops.open_lib        = mdl_op_open_lib;
    g_wrap_ops.read_lib        = mdl_op_read_lib;
    g_wrap_ops.close_lib       = mdl_op_close_lib;
    g_wrap_ops.alloc_dual_code = mdl_op_alloc_dual_code;
    g_wrap_ops.write_dual_code = mdl_op_write_dual_code;
    g_wrap_ops.seal_code_rx    = mdl_op_seal_code_rx;
    g_wrap_ops.alloc_data      = mdl_op_alloc_data;
    g_wrap_ops.free_data       = mdl_op_free_data;

    size_t host_count = 0U;
    const rbt_dl_host_sym_t *host_syms = rbt_musl_get_host_syms(&host_count);
    rc = rbt_dl_init(&g_dl_ctx, &g_wrap_ops, host_syms, host_count);
    if (rc != RBT_DL_OK) {
        return rc;
    }

    mdl_clear_pending_slot();
    mdl_clear_err();
    g_dl_bound = 1;
    return RBT_DL_OK;
}

void rbt_musl_dl_reset(void) {
    mdl_zero(&g_dl_ctx, sizeof(g_dl_ctx));
    mdl_zero(&g_dl_pal, sizeof(g_dl_pal));
    mdl_zero(&g_base_ops, sizeof(g_base_ops));
    mdl_zero(&g_wrap_ops, sizeof(g_wrap_ops));
    mdl_zero(g_so_slot_used, sizeof(g_so_slot_used));
    mdl_clear_pending_slot();
    mdl_clear_err();
    g_dl_custom_dir = false;
    g_dl_use_so_arena = false;
    g_dl_bound = 0;
}

rbt_dl_ctx_t *rbt_musl_dl_ctx(void) {
    return g_dl_bound ? &g_dl_ctx : NULL;
}

/* --- Strong POSIX dlopen/dlsym/dlclose/dlerror definitions --- */

static void *mdl_lookup_host_symbol(const char *symbol) {
    if (symbol == NULL || symbol[0] == '\0') {
        return NULL;
    }
    size_t count = 0U;
    const rbt_dl_host_sym_t *syms = rbt_musl_get_host_syms(&count);
    if (syms == NULL || count == 0U) {
        return NULL;
    }
    for (size_t i = 0U; i < count; i++) {
        if (syms[i].name != NULL && mdl_streq(syms[i].name, symbol)) {
            return (void *)(uintptr_t)syms[i].addr;
        }
    }
    return NULL;
}

static void *mdl_open_one(const char *path) {
    mdl_clear_pending_slot();
    rbt_dl_handle_t h = rbt_dl_open(&g_dl_ctx, path);
    mdl_clear_pending_slot();
    return h;
}

void *rbt_musl_dlopen(const char *filename, int flags) {
    (void)flags;
    if (!g_dl_bound) {
        mdl_set_err("dlopen: dynamic loader not bound");
        return NULL;
    }
    mdl_clear_err();

    if (filename == NULL) {
        return &g_musl_dl_self_handle;
    }
    if (filename[0] == '\0') {
        mdl_set_err("dlopen: empty library path");
        return NULL;
    }

    if (g_dl_custom_dir) {
        void *h = mdl_open_one(filename);
        if (h == NULL) {
            const char *e = rbt_dl_error(&g_dl_ctx);
            mdl_set_err(e != NULL ? e : "dlopen failed");
        }
        return h;
    }

    if (filename[0] == '/') {
        const char *rel = filename + 1;
        if (rel[0] == '\0') {
            mdl_set_err("dlopen: invalid absolute path");
            return NULL;
        }
        void *h = mdl_open_one(rel);
        if (h == NULL) {
            const char *e = rbt_dl_error(&g_dl_ctx);
            mdl_set_err(e != NULL ? e : "dlopen failed");
        }
        return h;
    }

    /* Relative name: search /pkg first, then /usr/lib. */
    char cand[RBT_DL_NAME_MAX];
    if (mdl_build_prefixed("pkg/", filename, cand, sizeof(cand))) {
        void *h = mdl_open_one(cand);
        if (h != NULL) {
            return h;
        }
    }
    if (mdl_build_prefixed("usr/lib/", filename, cand, sizeof(cand))) {
        void *h = mdl_open_one(cand);
        if (h != NULL) {
            return h;
        }
        const char *e = rbt_dl_error(&g_dl_ctx);
        mdl_set_err(e != NULL ? e : "dlopen failed");
        return NULL;
    }
    mdl_set_err("dlopen: library name too long");
    return NULL;
}

void *rbt_musl_dlsym(void *handle, const char *symbol) {
    if (!g_dl_bound) {
        mdl_set_err("dlsym: dynamic loader not bound");
        return NULL;
    }
    mdl_clear_err();
    if (symbol == NULL || symbol[0] == '\0') {
        mdl_set_err("dlsym: invalid symbol name");
        return NULL;
    }

    if (handle == NULL || handle == &g_musl_dl_self_handle) {
        void *addr = mdl_lookup_host_symbol(symbol);
        if (addr == NULL) {
            mdl_set_err("dlsym: host symbol not found");
        }
        return addr;
    }

    void *addr = rbt_dl_sym(&g_dl_ctx, (rbt_dl_handle_t)handle, symbol);
    if (addr == NULL) {
        const char *e = rbt_dl_error(&g_dl_ctx);
        mdl_set_err(e != NULL ? e : "dlsym: symbol not found");
    }
    return addr;
}

int rbt_musl_dlclose(void *handle) {
    if (!g_dl_bound) {
        mdl_set_err("dlclose: dynamic loader not bound");
        return -1;
    }
    mdl_clear_err();
    if (handle == NULL || handle == &g_musl_dl_self_handle) {
        return 0;
    }
    int rc = rbt_dl_close(&g_dl_ctx, (rbt_dl_handle_t)handle);
    if (rc != RBT_DL_OK) {
        const char *e = rbt_dl_error(&g_dl_ctx);
        mdl_set_err(e != NULL ? e : "dlclose failed");
        return -1;
    }
    return 0;
}

char *rbt_musl_dlerror(void) {
    if (!g_dl_has_err) {
        return NULL;
    }
    g_dl_has_err = false;
    return g_dl_err;
}

extern const unsigned char __ehdr_start[] __attribute__((weak));

int rbt_musl_dladdr(const void *addr, rbt_dl_info_t *info) {
    if (addr == NULL || info == NULL) {
        return 0;
    }
    uint64_t target = (uint64_t)(uintptr_t)addr;

    if (g_dl_bound) {
        for (uint32_t m = 0U; m < RBT_DL_MAX_MODS; m++) {
            const rbt_dl_mod_t *mod = &g_dl_ctx.mods[m];
            if (mod->state != RBT_DL_MOD_LOADED) {
                continue;
            }
            bool matched = false;
            uint64_t base = UINT64_MAX;
            for (uint32_t s = 0U; s < mod->seg_count; s++) {
                const rbt_dl_seg_t *seg = &mod->segs[s];
                if (!seg->allocated || seg->page_count == 0U) {
                    continue;
                }
                if (seg->mapped_va < base) {
                    base = seg->mapped_va;
                }
                uint64_t seg_end = seg->mapped_va + seg->page_count * RBT_DL_PAGE_SIZE;
                if (target >= seg->mapped_va && target < seg_end) {
                    matched = true;
                }
            }
            if (matched && base != UINT64_MAX) {
                info->dli_fname = mod->name;
                info->dli_fbase = (void *)(uintptr_t)base;
                info->dli_sname = NULL;
                info->dli_saddr = NULL;
                return 1;
            }
        }
    }

#ifndef RBT_PAL_HOST_MOCK
    if (__ehdr_start != NULL &&
        __ehdr_start[0] == 0x7FU &&
        __ehdr_start[1] == (unsigned char)'E' &&
        __ehdr_start[2] == (unsigned char)'L' &&
        __ehdr_start[3] == (unsigned char)'F' &&
        __ehdr_start[MDL_EI_CLASS] == MDL_ELFCLASS64 &&
        __ehdr_start[MDL_EI_DATA] == MDL_ELFDATA2LSB) {
        uint64_t phoff = mdl_u64(__ehdr_start + 32U);
        uint16_t phent = mdl_u16(__ehdr_start + 54U);
        uint16_t phnum = mdl_u16(__ehdr_start + 56U);
        if (phoff >= MDL_EHDR_SIZE && phent >= MDL_PHDR_SIZE && phnum > 0U && phnum <= 32U) {
            for (uint16_t i = 0U; i < phnum; i++) {
                const uint8_t *ph = __ehdr_start + phoff + (size_t)i * phent;
                if (mdl_u32(ph) != MDL_PT_LOAD) {
                    continue;
                }
                uint64_t vaddr = mdl_u64(ph + 16U);
                uint64_t memsz = mdl_u64(ph + 40U);
                if (memsz > 0U && target >= vaddr && target < vaddr + memsz) {
                    info->dli_fname = "rbt-guest";
                    info->dli_fbase = (void *)(uintptr_t)__ehdr_start;
                    info->dli_sname = NULL;
                    info->dli_saddr = NULL;
                    return 1;
                }
            }
        }
    }
#endif

    return 0;
}

#ifndef RBT_PAL_HOST_MOCK
void *dlopen(const char *filename, int flags) {
    return rbt_musl_dlopen(filename, flags);
}

void *dlsym(void *handle, const char *symbol) {
    return rbt_musl_dlsym(handle, symbol);
}

int dlclose(void *handle) {
    return rbt_musl_dlclose(handle);
}

char *dlerror(void) {
    return rbt_musl_dlerror();
}

int dladdr(const void *addr, rbt_dl_info_t *info) {
    return rbt_musl_dladdr(addr, info);
}
#endif
