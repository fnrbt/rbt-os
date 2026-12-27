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
#define MDL_PT_PHDR      6U
#define MDL_PF_X         1U
#define MDL_PF_W         2U
#define MDL_EHDR_SIZE    64U
#define MDL_PHDR_SIZE    56U

#define MDL_TLS_MAX_THREADS  64U
#define MDL_TLS_BLOCK_BYTES  128U
#define MDL_TLS_ALIGN_MAX    64U

typedef struct mdl_pending_slot {
    rbt_so_slot_plan_t plan;
    uint64_t           file_handle;
    uint32_t           dual_next;
    uint32_t           rw_next;
    bool               active;
    bool               any_alloc;
    bool               any_sealed;
} mdl_pending_slot_t;

typedef struct mdl_tls_entry {
    uint64_t modid;
    uint8_t *ptr;
    size_t   size;
    bool     from_pal;
    uint8_t  slab[MDL_TLS_BLOCK_BYTES + MDL_TLS_ALIGN_MAX];
} mdl_tls_entry_t;

typedef struct mdl_tls_thread {
    uint64_t        thread_key;
    bool            active;
    mdl_tls_entry_t entries[RBT_DL_MAX_MODS];
} mdl_tls_thread_t;

/* Sentinel handle returned for dlopen(NULL, ...) / built-in SONAMEs / RTLD_DEFAULT. */
static uint8_t g_musl_dl_self_handle;

/* Process-global dynamic loader state (single-process ring-3 user process). */
static rbt_dl_pal_ctx_t     g_dl_pal;
static rbt_dl_ctx_t         g_dl_ctx;
static rbt_dl_ops_t         g_base_ops;
static rbt_dl_ops_t         g_wrap_ops;
static int                  g_dl_bound;
static bool                 g_dl_custom_dir;
static bool                 g_dl_use_so_arena;
static bool                 g_dl_shared_libc;
static bool                 g_dl_has_err;
static char                 g_dl_err[RBT_DL_ERR_MAX];

/* Contiguous RX+RW slot reservation state (ring-3 rbt-os only). */
static uint8_t              g_so_slot_used[RBT_SO_SLOT_COUNT];
static mdl_pending_slot_t   g_slot_stack[RBT_DL_MAX_DEPTH];
static uint32_t             g_slot_depth;

/* Per-thread dynamic TLS table (BSS-backed; zero heap for blocks <= 1024 B). */
static mdl_tls_thread_t     g_tls_threads[MDL_TLS_MAX_THREADS];
#ifdef RBT_PAL_HOST_MOCK
static uint64_t             g_mock_tls_tid = 1ULL;
#endif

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

/* --- Built-in host runtime SONAMEs --- */

bool rbt_musl_is_builtin_soname(const char *soname) {
    if (soname == NULL || soname[0] == '\0') {
        return false;
    }
    return mdl_streq(soname, "libc.musl-x86_64.so.1") ||
           mdl_streq(soname, "libc.so.6") ||
           mdl_streq(soname, "libm.so.6") ||
           mdl_streq(soname, "libpthread.so.0") ||
           mdl_streq(soname, "libdl.so.2") ||
           mdl_streq(soname, "librt.so.1") ||
           mdl_streq(soname, "libstdc++.so.6") ||
           mdl_streq(soname, "libgcc_s.so.1");
}

static bool mdl_is_builtin_active(const char *soname) {
    if (soname == NULL || soname[0] == '\0') {
        return false;
    }
    if (g_dl_shared_libc && mdl_streq(soname, "libc.musl-x86_64.so.1")) {
        return false;
    }
    return rbt_musl_is_builtin_soname(soname);
}

/* --- Contiguous RO+RX+RW slot reservation for 2..8 PT_LOAD .so images --- */

static mdl_pending_slot_t *mdl_cur_slot(void) {
    if (g_slot_depth == 0U) {
        return NULL;
    }
    mdl_pending_slot_t *ps = &g_slot_stack[g_slot_depth - 1U];
    return ps->active ? ps : NULL;
}

static void mdl_pop_slot(bool release_if_unsealed) {
    if (g_slot_depth == 0U) {
        return;
    }
    g_slot_depth--;
    mdl_pending_slot_t *ps = &g_slot_stack[g_slot_depth];
    if (ps->active && release_if_unsealed && !ps->any_alloc && !ps->any_sealed &&
        ps->plan.slot >= 0 && (uint32_t)ps->plan.slot < RBT_SO_SLOT_COUNT) {
        g_so_slot_used[ps->plan.slot] = 0U;
    }
    mdl_zero(ps, sizeof(*ps));
}

static void mdl_clear_all_pending_slots(bool release_unsealed) {
    while (g_slot_depth > 0U) {
        mdl_pop_slot(release_unsealed);
    }
}

typedef struct mdl_raw_seg {
    uint64_t vstart;
    uint64_t vend;
    bool     is_rw;
    bool     is_exec;
} mdl_raw_seg_t;

static int mdl_build_slot_plan_from_segs(const mdl_raw_seg_t *segs,
                                         uint32_t load_count,
                                         uint32_t slot_index,
                                         rbt_so_slot_plan_t *out_plan) {
    if (segs == NULL || out_plan == NULL || slot_index >= RBT_SO_SLOT_COUNT) {
        return RBT_DL_ERR_INVAL;
    }
    if (load_count < 2U || load_count > RBT_DL_MAX_SEGS) {
        return RBT_DL_ERR_FORMAT;
    }

    for (uint32_t i = 0U; i < load_count; i++) {
        for (uint32_t j = i + 1U; j < load_count; j++) {
            if (segs[i].vstart < segs[j].vend && segs[j].vstart < segs[i].vend) {
                return RBT_DL_ERR_FORMAT;
            }
        }
    }

    bool has_ro_rx = false;
    bool has_rw = false;
    uint64_t ro_rx_min = UINT64_MAX;
    uint64_t ro_rx_max = 0ULL;
    uint64_t rw_min = UINT64_MAX;
    uint64_t rw_max = 0ULL;

    for (uint32_t i = 0U; i < load_count; i++) {
        if (segs[i].is_rw) {
            has_rw = true;
            if (segs[i].vstart < rw_min) {
                rw_min = segs[i].vstart;
            }
            if (segs[i].vend > rw_max) {
                rw_max = segs[i].vend;
            }
        } else {
            has_ro_rx = true;
            if (segs[i].vstart < ro_rx_min) {
                ro_rx_min = segs[i].vstart;
            }
            if (segs[i].vend > ro_rx_max) {
                ro_rx_max = segs[i].vend;
            }
        }
    }

    if (!has_ro_rx || !has_rw || ro_rx_max > rw_min ||
        rw_min <= ro_rx_min || rw_max <= rw_min) {
        return RBT_DL_ERR_FORMAT;
    }

    uint64_t span_ro_rx = rw_min - ro_rx_min;
    uint64_t span_rw = rw_max - rw_min;
    uint64_t rw_limit = (uint64_t)RBT_SO_SLOT_RW_PAGES * (uint64_t)RBT_DL_PAGE_SIZE;
    if (span_ro_rx > RBT_SO_SLOT_RX_BYTES || span_rw > rw_limit) {
        return RBT_DL_ERR_NOMEM;
    }

    uint64_t slot_base = RBT_SO_ARENA_BASE + (uint64_t)slot_index * RBT_SO_SLOT_STRIDE;
    uint64_t boundary = slot_base + RBT_SO_SLOT_RX_BYTES;
    if (rw_min > boundary) {
        return RBT_DL_ERR_FORMAT;
    }
    uint64_t load_bias = boundary - rw_min;

    mdl_zero(out_plan, sizeof(*out_plan));
    out_plan->slot = (int)slot_index;
    out_plan->load_bias = load_bias;
    out_plan->ro_rx_min = ro_rx_min;
    out_plan->ro_rx_max = ro_rx_max;
    out_plan->rw_min = rw_min;
    out_plan->rw_max = rw_max;

    for (uint32_t i = 0U; i < load_count; i++) {
        if (segs[i].vstart > UINT64_MAX - load_bias) {
            return RBT_DL_ERR_FORMAT;
        }
        uint64_t hint = load_bias + segs[i].vstart;
        if (segs[i].is_exec) {
            if (hint < slot_base || segs[i].vend - segs[i].vstart > boundary - hint) {
                return RBT_DL_ERR_NOMEM;
            }
            out_plan->dual_hints[out_plan->dual_count++] = hint;
        } else if (segs[i].is_rw) {
            if (hint < boundary || segs[i].vend - segs[i].vstart > (slot_base + RBT_SO_SLOT_STRIDE) - hint) {
                return RBT_DL_ERR_NOMEM;
            }
            out_plan->rw_hints[out_plan->rw_count++] = hint;
        } else {
            if (hint < slot_base || segs[i].vend - segs[i].vstart > boundary - hint) {
                return RBT_DL_ERR_NOMEM;
            }
            out_plan->rw_hints[out_plan->rw_count++] = hint;
        }
    }
    return RBT_DL_OK;
}

int rbt_musl_compute_so_slot_plan(const void *elf_bytes, size_t elf_size,
                                  uint32_t slot_index,
                                  rbt_so_slot_plan_t *out_plan) {
    if (elf_bytes == NULL || elf_size < MDL_EHDR_SIZE || out_plan == NULL) {
        return RBT_DL_ERR_INVAL;
    }
    const uint8_t *eh = (const uint8_t *)elf_bytes;
    if (eh[0] != 0x7fU || eh[1] != 'E' || eh[2] != 'L' || eh[3] != 'F' ||
        eh[MDL_EI_CLASS] != MDL_ELFCLASS64 || eh[MDL_EI_DATA] != MDL_ELFDATA2LSB) {
        return RBT_DL_ERR_FORMAT;
    }
    if (mdl_u16(eh + 16U) != MDL_ET_DYN || mdl_u16(eh + 18U) != MDL_EM_X86_64) {
        return RBT_DL_ERR_FORMAT;
    }
    uint64_t phoff = mdl_u64(eh + 32U);
    uint16_t phentsize = mdl_u16(eh + 54U);
    uint16_t phnum = mdl_u16(eh + 56U);
    if (phentsize != MDL_PHDR_SIZE || phnum == 0U || phnum > RBT_DL_MAX_PHDRS) {
        return RBT_DL_ERR_FORMAT;
    }
    if (phoff > (uint64_t)elf_size || (uint64_t)phnum * MDL_PHDR_SIZE > (uint64_t)elf_size - phoff) {
        return RBT_DL_ERR_FORMAT;
    }

    mdl_raw_seg_t segs[RBT_DL_MAX_SEGS];
    uint32_t load_count = 0U;
    for (uint16_t i = 0U; i < phnum; i++) {
        const uint8_t *ph = eh + phoff + (size_t)i * MDL_PHDR_SIZE;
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
            return RBT_DL_ERR_ACCES;
        }
        if (load_count >= RBT_DL_MAX_SEGS) {
            return RBT_DL_ERR_FORMAT;
        }
        uint64_t vstart = vaddr & ~((uint64_t)RBT_DL_PAGE_SIZE - 1ULL);
        uint64_t vend = 0ULL;
        if (vaddr > UINT64_MAX - memsz || !mdl_align_up_page(vaddr + memsz, &vend)) {
            return RBT_DL_ERR_FORMAT;
        }
        segs[load_count].vstart = vstart;
        segs[load_count].vend = vend;
        segs[load_count].is_rw = (flags & MDL_PF_W) != 0U;
        segs[load_count].is_exec = (flags & MDL_PF_X) != 0U;
        load_count++;
    }
    return mdl_build_slot_plan_from_segs(segs, load_count, slot_index, out_plan);
}

static void mdl_try_reserve_so_slot(uint64_t file_size, uint64_t handle) {
    if (!g_dl_use_so_arena || file_size < MDL_EHDR_SIZE || g_slot_depth >= RBT_DL_MAX_DEPTH) {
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

    mdl_raw_seg_t segs[RBT_DL_MAX_SEGS];
    uint32_t load_count = 0U;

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
        if (load_count >= RBT_DL_MAX_SEGS) {
            return;
        }
        uint64_t vstart = vaddr & ~((uint64_t)RBT_DL_PAGE_SIZE - 1ULL);
        uint64_t vend = 0ULL;
        if (vaddr > UINT64_MAX - memsz || !mdl_align_up_page(vaddr + memsz, &vend)) {
            return;
        }
        segs[load_count].vstart = vstart;
        segs[load_count].vend = vend;
        segs[load_count].is_rw = (flags & MDL_PF_W) != 0U;
        segs[load_count].is_exec = (flags & MDL_PF_X) != 0U;
        load_count++;
    }

    for (uint32_t s = 0U; s < RBT_SO_SLOT_COUNT; s++) {
        if (g_so_slot_used[s]) {
            continue;
        }
        rbt_so_slot_plan_t plan;
        if (mdl_build_slot_plan_from_segs(segs, load_count, s, &plan) == RBT_DL_OK) {
            mdl_pending_slot_t *ps = &g_slot_stack[g_slot_depth++];
            mdl_zero(ps, sizeof(*ps));
            ps->plan = plan;
            ps->file_handle = handle;
            ps->active = true;
            g_so_slot_used[s] = 1U;
            return;
        }
        return;
    }
}

/* --- Wrapped rbt_dl_ops_t callbacks --- */

static bool mdl_op_is_builtin_soname(void *ctx, const char *soname) {
    (void)ctx;
    return mdl_is_builtin_active(soname);
}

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
    mdl_pending_slot_t *ps = mdl_cur_slot();
    if (ps != NULL && ps->file_handle == handle) {
        mdl_pop_slot(!ps->any_alloc && !ps->any_sealed);
    }
    return g_base_ops.close_lib(g_base_ops.ctx, handle);
}

static int mdl_op_alloc_dual_code(void *ctx, uint64_t page_count,
                                  uint64_t *out_region_id, uint64_t *out_rx_va) {
    (void)ctx;
#ifndef RBT_PAL_HOST_MOCK
    mdl_pending_slot_t *ps = mdl_cur_slot();
    if (ps != NULL && ps->dual_next < ps->plan.dual_count && g_dl_use_so_arena) {
        uint64_t hint = ps->plan.dual_hints[ps->dual_next++];
        uint64_t rx_va = 0ULL;
        int64_t rid = rbt_pal_alloc_dual_code(hint, (size_t)page_count, &rx_va);
        if (rid >= 0 && rx_va == hint) {
            ps->any_alloc = true;
            *out_region_id = (uint64_t)rid;
            *out_rx_va = rx_va;
            return RBT_DL_OK;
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
        mdl_pending_slot_t *ps = mdl_cur_slot();
        if (ps != NULL) {
            ps->any_sealed = true;
        }
    }
    return rc;
}

static int mdl_op_alloc_data(void *ctx, uint64_t page_count, uint64_t *out_va) {
    (void)ctx;
#ifndef RBT_PAL_HOST_MOCK
    mdl_pending_slot_t *ps = mdl_cur_slot();
    if (ps != NULL && ps->rw_next < ps->plan.rw_count && g_dl_use_so_arena) {
        uint64_t hint = ps->plan.rw_hints[ps->rw_next++];
        void *ptr = rbt_pal_alloc_pages(hint, (size_t)page_count, RBT_PROT_READWRITE);
        if (ptr != NULL && (uint64_t)(uintptr_t)ptr == hint) {
            ps->any_alloc = true;
            *out_va = (uint64_t)(uintptr_t)ptr;
            return RBT_DL_OK;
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

#ifndef RBT_PAL_HOST_MOCK
static int mdl_op_protect_ro(void *ctx, uint64_t va, uint64_t page_count) {
    (void)ctx;
    if (va == 0ULL || page_count == 0ULL) {
        return RBT_DL_ERR_INVAL;
    }
    return (rbt_pal_protect_pages((void *)(uintptr_t)va, (size_t)page_count, RBT_PROT_READONLY) == 0)
               ? RBT_DL_OK
               : RBT_DL_ERR_ACCES;
}

static void mdl_op_invoke_init(void *ctx, uint64_t va) {
    (void)ctx;
    if (va != 0ULL) {
        ((void (*)(void))(uintptr_t)va)();
    }
}

static void mdl_op_invoke_fini(void *ctx, uint64_t va) {
    (void)ctx;
    if (va != 0ULL) {
        ((void (*)(void))(uintptr_t)va)();
    }
}
#endif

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
    g_wrap_ops.open_lib          = mdl_op_open_lib;
    g_wrap_ops.read_lib          = mdl_op_read_lib;
    g_wrap_ops.close_lib         = mdl_op_close_lib;
    g_wrap_ops.alloc_dual_code   = mdl_op_alloc_dual_code;
    g_wrap_ops.write_dual_code   = mdl_op_write_dual_code;
    g_wrap_ops.seal_code_rx      = mdl_op_seal_code_rx;
    g_wrap_ops.alloc_data        = mdl_op_alloc_data;
    g_wrap_ops.free_data         = mdl_op_free_data;
    g_wrap_ops.read_code         = g_base_ops.read_code;
    g_wrap_ops.read_data         = g_base_ops.read_data;
    g_wrap_ops.write_data        = g_base_ops.write_data;
    g_wrap_ops.is_builtin_soname = mdl_op_is_builtin_soname;
#ifndef RBT_PAL_HOST_MOCK
    g_wrap_ops.protect_ro        = mdl_op_protect_ro;
    g_wrap_ops.invoke_init       = mdl_op_invoke_init;
    g_wrap_ops.invoke_fini       = mdl_op_invoke_fini;
#endif

    size_t host_count = 0U;
    const rbt_dl_host_sym_t *host_syms = rbt_musl_get_host_syms(&host_count);
    rc = rbt_dl_init(&g_dl_ctx, &g_wrap_ops, host_syms, host_count);
    if (rc != RBT_DL_OK) {
        return rc;
    }

    mdl_clear_all_pending_slots(true);
    mdl_zero(g_tls_threads, sizeof(g_tls_threads));
    mdl_clear_err();
    g_dl_shared_libc = false;
    g_dl_bound = 1;
    return RBT_DL_OK;
}

void rbt_musl_dl_set_shared_libc(bool enabled) {
    g_dl_shared_libc = enabled;
}

bool rbt_musl_dl_using_shared_libc(void) {
    return g_dl_shared_libc;
}

void rbt_musl_dl_reset(void) {
    mdl_zero(&g_dl_ctx, sizeof(g_dl_ctx));
    mdl_zero(&g_dl_pal, sizeof(g_dl_pal));
    mdl_zero(&g_base_ops, sizeof(g_base_ops));
    mdl_zero(&g_wrap_ops, sizeof(g_wrap_ops));
    mdl_zero(g_so_slot_used, sizeof(g_so_slot_used));
    mdl_zero(g_slot_stack, sizeof(g_slot_stack));
    g_slot_depth = 0U;
    mdl_zero(g_tls_threads, sizeof(g_tls_threads));
#ifdef RBT_PAL_HOST_MOCK
    g_mock_tls_tid = 1ULL;
#endif
    mdl_clear_err();
    g_dl_custom_dir = false;
    g_dl_use_so_arena = false;
    g_dl_shared_libc = false;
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
    mdl_clear_all_pending_slots(true);
    rbt_dl_handle_t h = rbt_dl_open(&g_dl_ctx, path);
    mdl_clear_all_pending_slots(h == NULL);
    return h;
}

void *rbt_musl_dlopen(const char *filename, int flags) {
    (void)flags;
    if (!g_dl_bound) {
        mdl_set_err("dlopen: dynamic loader not bound");
        return NULL;
    }
    mdl_clear_err();

    if (filename == NULL || mdl_is_builtin_active(filename)) {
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

    /* Already-normalized package/lib path (e.g. round-tripped from dladdr().dli_fname). */
    if ((filename[0] == 'p' && filename[1] == 'k' && filename[2] == 'g' && filename[3] == '/') ||
        (filename[0] == 'u' && filename[1] == 's' && filename[2] == 'r' && filename[3] == '/' &&
         filename[4] == 'l' && filename[5] == 'i' && filename[6] == 'b' && filename[7] == '/')) {
        void *h = mdl_open_one(filename);
        if (h != NULL) {
            return h;
        }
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
        if (addr == NULL && g_dl_shared_libc) {
            for (uint32_t i = 0U; i < RBT_DL_MAX_MODS; i++) {
                rbt_dl_mod_t *m = &g_dl_ctx.mods[i];
                if (m->state == RBT_DL_MOD_LOADED &&
                    (mdl_streq(m->soname, "libc.musl-x86_64.so.1") ||
                     mdl_streq(m->name, "libc.musl-x86_64.so.1"))) {
                    addr = rbt_dl_sym(&g_dl_ctx, m, symbol);
                    if (addr != NULL) {
                        break;
                    }
                }
            }
        }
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

static void mdl_tls_invalidate_modid(uint64_t modid) {
    if (modid == 0ULL) {
        return;
    }
    for (uint32_t t = 0U; t < MDL_TLS_MAX_THREADS; t++) {
        if (!g_tls_threads[t].active) {
            continue;
        }
        for (uint32_t e = 0U; e < RBT_DL_MAX_MODS; e++) {
            mdl_tls_entry_t *ent = &g_tls_threads[t].entries[e];
            if (ent->modid == modid) {
#ifndef RBT_PAL_HOST_MOCK
                if (ent->from_pal && ent->ptr != NULL && ent->size > 0U) {
                    size_t pages = (ent->size + RBT_DL_PAGE_SIZE - 1U) / RBT_DL_PAGE_SIZE;
                    (void)rbt_pal_free_pages(ent->ptr, pages);
                }
#endif
                ent->modid = 0ULL;
                ent->ptr = NULL;
                ent->size = 0U;
                ent->from_pal = false;
            }
        }
    }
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
    uint64_t closing_modid = 0ULL;
    for (uint32_t i = 0U; i < RBT_DL_MAX_MODS; i++) {
        if ((void *)&g_dl_ctx.mods[i] == handle &&
            g_dl_ctx.mods[i].state == RBT_DL_MOD_LOADED &&
            g_dl_ctx.mods[i].refcount == 1U &&
            g_dl_ctx.mods[i].has_tls) {
            closing_modid = g_dl_ctx.mods[i].tls_modid;
            break;
        }
    }
    int rc = rbt_dl_close(&g_dl_ctx, (rbt_dl_handle_t)handle);
    if (rc != RBT_DL_OK) {
        const char *e = rbt_dl_error(&g_dl_ctx);
        mdl_set_err(e != NULL ? e : "dlclose failed");
        return -1;
    }
    if (closing_modid != 0ULL) {
        mdl_tls_invalidate_modid(closing_modid);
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

/* --- Per-thread dynamic TLS (__tls_get_addr) --- */

#ifdef RBT_PAL_HOST_MOCK
void rbt_musl_tls_set_thread_id(uint64_t tid) {
    g_mock_tls_tid = (tid == 0ULL) ? 1ULL : tid;
}
#endif

static uint64_t mdl_current_thread_key(void) {
#ifdef RBT_PAL_HOST_MOCK
    return g_mock_tls_tid;
#elif defined(__x86_64__)
    uint64_t tp = 0ULL;
    __asm__ volatile("movq %%fs:0, %0" : "=r"(tp));
    return (tp != 0ULL) ? tp : 1ULL;
#else
    return 1ULL;
#endif
}

#ifdef RBT_PAL_HOST_MOCK
#include <pthread.h>
static pthread_mutex_t g_tls_lock = PTHREAD_MUTEX_INITIALIZER;
static void mdl_tls_lock(void) { pthread_mutex_lock(&g_tls_lock); }
static void mdl_tls_unlock(void) { pthread_mutex_unlock(&g_tls_lock); }
#else
static uint32_t g_tls_lock;
static void mdl_tls_lock(void) { rbt_pal_mutex_lock(&g_tls_lock); }
static void mdl_tls_unlock(void) { rbt_pal_mutex_unlock(&g_tls_lock); }
#endif

void rbt_musl_tls_cleanup_thread(uint64_t key) {
    if (key == 0ULL) {
        return;
    }
    mdl_tls_lock();
    for (uint32_t i = 0U; i < MDL_TLS_MAX_THREADS; i++) {
        if (g_tls_threads[i].active && g_tls_threads[i].thread_key == key) {
#ifndef RBT_PAL_HOST_MOCK
            for (uint32_t m = 0U; m < RBT_DL_MAX_MODS; m++) {
                if (g_tls_threads[i].entries[m].from_pal &&
                    g_tls_threads[i].entries[m].ptr != NULL &&
                    g_tls_threads[i].entries[m].size > 0U) {
                    size_t pages = g_tls_threads[i].entries[m].size / (size_t)RBT_DL_PAGE_SIZE;
                    (void)rbt_pal_free_pages(g_tls_threads[i].entries[m].ptr, pages);
                }
            }
#endif
            mdl_zero(&g_tls_threads[i], sizeof(g_tls_threads[i]));
            break;
        }
    }
    mdl_tls_unlock();
}

static mdl_tls_thread_t *mdl_find_or_create_thread(uint64_t key) {
    mdl_tls_thread_t *free_slot = NULL;
    for (uint32_t i = 0U; i < MDL_TLS_MAX_THREADS; i++) {
        if (g_tls_threads[i].active && g_tls_threads[i].thread_key == key) {
            return &g_tls_threads[i];
        }
        if (!g_tls_threads[i].active && free_slot == NULL) {
            free_slot = &g_tls_threads[i];
        }
    }
    if (free_slot != NULL) {
        mdl_zero(free_slot, sizeof(*free_slot));
        free_slot->thread_key = key;
        free_slot->active = true;
    }
    return free_slot;
}

void *rbt_musl_tls_get_addr(rbt_tls_index_t *ti) {
    if (!g_dl_bound || ti == NULL || ti->ti_module == 0ULL) {
        return NULL;
    }
    const rbt_dl_mod_t *mod = rbt_dl_find_tls_mod(&g_dl_ctx, ti->ti_module);
    if (mod == NULL) {
        return NULL;
    }
    uint64_t key = mdl_current_thread_key();
    mdl_tls_lock();
    mdl_tls_thread_t *th = mdl_find_or_create_thread(key);
    if (th == NULL) {
        mdl_tls_unlock();
        return NULL;
    }

    mdl_tls_entry_t *ent = NULL;
    mdl_tls_entry_t *free_ent = NULL;
    for (uint32_t i = 0U; i < RBT_DL_MAX_MODS; i++) {
        if (th->entries[i].modid == ti->ti_module) {
            ent = &th->entries[i];
            break;
        }
        if (th->entries[i].modid == 0ULL && free_ent == NULL) {
            free_ent = &th->entries[i];
        }
    }

    if (ent == NULL) {
        if (free_ent == NULL) {
            mdl_tls_unlock();
            return NULL;
        }
        uint64_t memsz = mod->tls_memsz;
        uint64_t align = (mod->tls_align >= 16ULL) ? mod->tls_align : 16ULL;
        if ((align & (align - 1ULL)) != 0ULL || align > MDL_TLS_ALIGN_MAX) {
            align = 16ULL;
        }

        uint8_t *block = NULL;
        bool from_pal = false;
        size_t alloc_sz = (size_t)memsz;
        if (memsz <= (uint64_t)MDL_TLS_BLOCK_BYTES) {
            uintptr_t raw = (uintptr_t)free_ent->slab;
            uintptr_t aligned = (raw + (uintptr_t)(align - 1ULL)) & ~(uintptr_t)(align - 1ULL);
            block = (uint8_t *)aligned;
            mdl_zero(block, (size_t)memsz);
        } else {
#ifndef RBT_PAL_HOST_MOCK
            size_t pages = (size_t)((memsz + (uint64_t)RBT_DL_PAGE_SIZE - 1ULL) /
                                    (uint64_t)RBT_DL_PAGE_SIZE);
            block = (uint8_t *)rbt_pal_alloc_pages(0ULL, pages, RBT_PROT_READWRITE);
            if (block != NULL) {
                alloc_sz = pages * (size_t)RBT_DL_PAGE_SIZE;
                mdl_zero(block, alloc_sz);
                from_pal = true;
            }
#else
            mdl_tls_unlock();
            return NULL;
#endif
        }
        if (block == NULL) {
            mdl_tls_unlock();
            return NULL;
        }

        if (mod->tls_filesz > 0ULL) {
            if (rbt_dl_read_mod_vaddr(&g_dl_ctx, mod, mod->tls_vaddr,
                                      block, (size_t)mod->tls_filesz) != RBT_DL_OK) {
#ifndef RBT_PAL_HOST_MOCK
                if (from_pal) {
                    size_t pages = alloc_sz / (size_t)RBT_DL_PAGE_SIZE;
                    (void)rbt_pal_free_pages(block, pages);
                }
#endif
                mdl_tls_unlock();
                return NULL;
            }
        }
        free_ent->modid = ti->ti_module;
        free_ent->ptr = block;
        free_ent->size = alloc_sz;
        free_ent->from_pal = from_pal;
        ent = free_ent;
    }

    uint8_t *ret = (ti->ti_offset >= mod->tls_memsz) ? NULL : (ent->ptr + ti->ti_offset);
    mdl_tls_unlock();
    return ret;
}

/* --- dl_iterate_phdr over host ELF + all loaded rbt_dl modules --- */

int rbt_musl_dl_iterate_phdr(rbt_dl_phdr_cb_t callback, void *data) {
    if (callback == NULL) {
        return 0;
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
        if (phoff >= MDL_EHDR_SIZE && phent >= MDL_PHDR_SIZE && phnum > 0U && phnum <= 64U) {
            /* Omit empty PT_GNU_EH_FRAME headers (p_memsz == 0) so libgcc_eh's
             * _Unwind_Find_FDE never dereferences NULL on static host ELFs.
             * Keep static storage so callers caching dlpi_phdr never retain a
             * dangling stack pointer across dl_iterate_phdr() calls. */
            static uint8_t filtered_phdrs[64U * 56U];
            uint16_t out_phnum = 0U;
            if (phent == 56U) {
                for (uint16_t i = 0U; i < phnum; i++) {
                    const uint8_t *ph = __ehdr_start + phoff + (size_t)i * 56U;
                    uint32_t ptype = mdl_u32(ph);
                    uint64_t pmemsz = mdl_u64(ph + 40U);
                    if (ptype == 0x6474e550U && pmemsz == 0ULL) {
                        continue;
                    }
                    mdl_copy((char *)(filtered_phdrs + (size_t)out_phnum * 56U), (const char *)ph, 56U);
                    out_phnum++;
                }
            }
            rbt_dl_phdr_info_t hinfo;
            mdl_zero(&hinfo, sizeof(hinfo));
            hinfo.dlpi_addr = (mdl_u16(__ehdr_start + 16U) == MDL_ET_DYN)
                                  ? (uint64_t)(uintptr_t)__ehdr_start
                                  : 0ULL;
            hinfo.dlpi_name = "";
            hinfo.dlpi_phdr = (phent == 56U)
                                  ? (const void *)filtered_phdrs
                                  : (const void *)(__ehdr_start + phoff);
            hinfo.dlpi_phnum = (phent == 56U) ? out_phnum : phnum;
            if (g_dl_bound) {
                /* Must match rbt_dl_iterate_phdr()'s dlpi_adds/dlpi_subs exactly
                 * so libgcc_eh's frame_hdr_cache does not thrash/invalidate itself
                 * on every lookup between the host ELF and loaded .so modules. */
                hinfo.dlpi_adds = g_dl_ctx.mods_added;
                hinfo.dlpi_subs = g_dl_ctx.mods_removed;
            } else {
                hinfo.dlpi_adds = 0ULL;
            }
            int rc = callback(&hinfo, sizeof(hinfo), data);
            if (rc != 0) {
                return rc;
            }
        }
    }
#endif

    if (g_dl_bound) {
        return rbt_dl_iterate_phdr(&g_dl_ctx, callback, data);
    }
    return 0;
}

#ifndef RBT_PAL_HOST_MOCK
__attribute__((weak)) void *dlopen(const char *filename, int flags) {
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

int dl_iterate_phdr(rbt_dl_phdr_cb_t callback, void *data) {
    return rbt_musl_dl_iterate_phdr(callback, data);
}

void *__tls_get_addr(rbt_tls_index_t *ti) {
    return rbt_musl_tls_get_addr(ti);
}
#endif
