/* Host C11 integration test suite for user/libc/rbt_dl_pal.{h,c}.
 *
 * Exercises the freestanding strict-W^X ELF64 dynamic loader wired directly
 * through rbt_dl_pal_ops() onto mocked Packages/1, VfsScope, DualCodeWx ->
 * immutable CodeRx, and RW page allocations.
 */
#include "rbt_dl_pal.h"

#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int g_passed = 0;

#define RUN_TEST(fn)                                    \
    do {                                                \
        fn();                                           \
        g_passed++;                                     \
        printf("[PASS] %s\n", #fn);                     \
    } while (0)

/* --------------------------------------------------------------------------
 * Minimal ELF64 ET_DYN / EM_X86_64 image builder
 * -------------------------------------------------------------------------- */

#define T_EI_CLASS           4U
#define T_EI_DATA            5U
#define T_EI_VERSION         6U
#define T_ELFCLASS64         2U
#define T_ELFDATA2LSB        1U
#define T_EV_CURRENT         1U
#define T_ET_DYN             3U
#define T_EM_X86_64          62U

#define T_PT_LOAD            1U
#define T_PT_DYNAMIC         2U

#define T_PF_X               1U
#define T_PF_W               2U
#define T_PF_R               4U

#define T_DT_NULL            0LL
#define T_DT_NEEDED          1LL
#define T_DT_HASH            4LL
#define T_DT_STRTAB          5LL
#define T_DT_SYMTAB          6LL
#define T_DT_RELA            7LL
#define T_DT_RELASZ          8LL
#define T_DT_RELAENT         9LL
#define T_DT_STRSZ           10LL
#define T_DT_SYMENT          11LL

#define T_SHN_UNDEF          0U
#define T_SHN_TEXT           1U
#define T_SHN_DATA           2U

#define T_STB_GLOBAL         1U
#define T_STT_OBJECT         1U
#define T_STT_FUNC           2U

#define T_R_X86_64_GLOB_DAT  6U

#define SO_PAGE              4096U
#define SO_CODE_VA           0x0000ULL
#define SO_DATA_VA           0x1000ULL
#define SO_IMAGE_SIZE        (2U * SO_PAGE)

static void put16(uint8_t *p, uint16_t v) {
    p[0] = (uint8_t)(v & 0xffU);
    p[1] = (uint8_t)((v >> 8U) & 0xffU);
}

static void put32(uint8_t *p, uint32_t v) {
    p[0] = (uint8_t)(v & 0xffU);
    p[1] = (uint8_t)((v >> 8U) & 0xffU);
    p[2] = (uint8_t)((v >> 16U) & 0xffU);
    p[3] = (uint8_t)((v >> 24U) & 0xffU);
}

static void put64(uint8_t *p, uint64_t v) {
    put32(p, (uint32_t)(v & 0xffffffffULL));
    put32(p + 4U, (uint32_t)(v >> 32U));
}

static uint64_t get64(const uint8_t *p) {
    uint64_t lo = (uint64_t)p[0] | ((uint64_t)p[1] << 8U) |
                  ((uint64_t)p[2] << 16U) | ((uint64_t)p[3] << 24U);
    uint64_t hi = (uint64_t)p[4] | ((uint64_t)p[5] << 8U) |
                  ((uint64_t)p[6] << 16U) | ((uint64_t)p[7] << 24U);
    return lo | (hi << 32U);
}

static uint32_t t_sysv_hash(const char *s) {
    uint32_t h = 0U;
    for (const unsigned char *p = (const unsigned char *)s; *p != 0U; p++) {
        h = (h << 4U) + (uint32_t)(*p);
        uint32_t g = h & 0xf0000000U;
        if (g != 0U) {
            h ^= g >> 24U;
        }
        h &= ~g;
    }
    return h;
}

static void emit_ehdr(uint8_t *buf, uint16_t e_phnum) {
    memset(buf, 0, 64U);
    buf[0] = 0x7fU;
    buf[1] = 'E';
    buf[2] = 'L';
    buf[3] = 'F';
    buf[T_EI_CLASS] = T_ELFCLASS64;
    buf[T_EI_DATA] = T_ELFDATA2LSB;
    buf[T_EI_VERSION] = T_EV_CURRENT;
    put16(buf + 16U, T_ET_DYN);
    put16(buf + 18U, T_EM_X86_64);
    put32(buf + 20U, T_EV_CURRENT);
    put64(buf + 32U, 64U);
    put16(buf + 52U, 64U);
    put16(buf + 54U, 56U);
    put16(buf + 56U, e_phnum);
}

static void emit_phdr(uint8_t *buf, uint32_t p_type, uint32_t p_flags,
                      uint64_t p_offset, uint64_t p_vaddr,
                      uint64_t p_filesz, uint64_t p_memsz, uint64_t p_align) {
    put32(buf + 0U, p_type);
    put32(buf + 4U, p_flags);
    put64(buf + 8U, p_offset);
    put64(buf + 16U, p_vaddr);
    put64(buf + 24U, p_vaddr);
    put64(buf + 32U, p_filesz);
    put64(buf + 40U, p_memsz);
    put64(buf + 48U, p_align);
}

static void emit_dyn(uint8_t *buf, int64_t tag, uint64_t val) {
    put64(buf + 0U, (uint64_t)tag);
    put64(buf + 8U, val);
}

static void emit_sym(uint8_t *buf, uint32_t st_name, uint8_t bind,
                     uint8_t type, uint16_t shndx, uint64_t value,
                     uint64_t size) {
    put32(buf + 0U, st_name);
    buf[4U] = (uint8_t)((bind << 4U) | (type & 0x0fU));
    buf[5U] = 0U;
    put16(buf + 6U, shndx);
    put64(buf + 8U, value);
    put64(buf + 16U, size);
}

static void emit_rela(uint8_t *buf, uint64_t r_offset, uint32_t sym_idx,
                      uint32_t r_type, int64_t r_addend) {
    uint64_t info = ((uint64_t)sym_idx << 32U) | (uint64_t)r_type;
    put64(buf + 0U, r_offset);
    put64(buf + 8U, info);
    put64(buf + 16U, (uint64_t)r_addend);
}

/* Build libdep.so:
 *   - RX segment at [0x0000, 0x1000): exports `dep_answer` @ 0x0200
 *   - RW segment at [0x1000, 0x2000): exports `dep_state`  @ 0x1000 (initial 42)
 */
static size_t build_libdep_so(uint8_t *img, size_t cap) {
    assert(cap >= SO_IMAGE_SIZE);
    memset(img, 0, SO_IMAGE_SIZE);

    const uint64_t dyn_off    = 0x0300U;
    const uint64_t strtab_off = 0x0400U;
    const uint64_t symtab_off = 0x0480U;
    const uint64_t hash_off   = 0x0580U;

    const char *s1 = "dep_answer";
    const char *s2 = "dep_state";
    size_t off1 = 1U;
    size_t off2 = off1 + strlen(s1) + 1U;
    size_t strsz = off2 + strlen(s2) + 1U;
    memcpy(img + strtab_off + off1, s1, strlen(s1) + 1U);
    memcpy(img + strtab_off + off2, s2, strlen(s2) + 1U);

    /* 3 symbols: UNDEF, dep_answer, dep_state */
    emit_sym(img + symtab_off + 24U * 0U, 0U, 0U, 0U, T_SHN_UNDEF, 0U, 0U);
    emit_sym(img + symtab_off + 24U * 1U, (uint32_t)off1,
             T_STB_GLOBAL, T_STT_FUNC, T_SHN_TEXT, 0x0200ULL, 16U);
    emit_sym(img + symtab_off + 24U * 2U, (uint32_t)off2,
             T_STB_GLOBAL, T_STT_OBJECT, T_SHN_DATA, SO_DATA_VA, 8U);

    /* SysV DT_HASH with nbucket=1, nchain=3 */
    put32(img + hash_off + 0U, 1U);
    put32(img + hash_off + 4U, 3U);
    put32(img + hash_off + 8U, 1U);  /* bucket[0] -> 1 */
    put32(img + hash_off + 12U, 0U); /* chain[0] */
    put32(img + hash_off + 16U, 2U); /* chain[1] -> 2 */
    put32(img + hash_off + 20U, 0U); /* chain[2] */
    (void)t_sysv_hash;

    /* Code stub bytes at 0x0200: mov eax, 42; ret */
    static const uint8_t stub[] = { 0xb8U, 0x2aU, 0x00U, 0x00U, 0x00U, 0xc3U };
    memcpy(img + 0x0200U, stub, sizeof(stub));

    /* RW data at 0x1000 */
    put64(img + SO_DATA_VA, 42ULL);

    /* Dynamic entries */
    uint8_t *d = img + dyn_off;
    emit_dyn(d, T_DT_STRTAB, strtab_off); d += 16U;
    emit_dyn(d, T_DT_STRSZ, strsz);       d += 16U;
    emit_dyn(d, T_DT_SYMTAB, symtab_off); d += 16U;
    emit_dyn(d, T_DT_SYMENT, 24U);        d += 16U;
    emit_dyn(d, T_DT_HASH, hash_off);     d += 16U;
    emit_dyn(d, T_DT_NULL, 0U);           d += 16U;
    size_t dyn_sz = (size_t)(d - (img + dyn_off));

    emit_ehdr(img, 3U);
    emit_phdr(img + 64U + 56U * 0U, T_PT_LOAD, T_PF_R | T_PF_X,
              0U, SO_CODE_VA, SO_PAGE, SO_PAGE, SO_PAGE);
    emit_phdr(img + 64U + 56U * 1U, T_PT_LOAD, T_PF_R | T_PF_W,
              SO_PAGE, SO_DATA_VA, SO_PAGE, SO_PAGE, SO_PAGE);
    emit_phdr(img + 64U + 56U * 2U, T_PT_DYNAMIC, T_PF_R,
              dyn_off, dyn_off, dyn_sz, dyn_sz, 8U);
    return SO_IMAGE_SIZE;
}

/* Build libapp.so:
 *   - DT_NEEDED: "libdep.so"
 *   - RX segment at [0x0000, 0x1000): exports `app_entry` @ 0x0240
 *   - RW segment at [0x1000, 0x2000):
 *       exports `app_got_dep` @ 0x1000 (relocated via R_X86_64_GLOB_DAT to `dep_answer`)
 */
static size_t build_libapp_so(uint8_t *img, size_t cap, const char *needed_name) {
    assert(cap >= SO_IMAGE_SIZE);
    memset(img, 0, SO_IMAGE_SIZE);

    const uint64_t dyn_off    = 0x0300U;
    const uint64_t strtab_off = 0x0400U;
    const uint64_t symtab_off = 0x0480U;
    const uint64_t hash_off   = 0x0580U;
    const uint64_t rela_off   = 0x0600U;

    const char *s_entry = "app_entry";
    const char *s_got   = "app_got_dep";
    const char *s_imp   = "dep_answer";

    size_t off_needed = 1U;
    size_t off_entry  = off_needed + strlen(needed_name) + 1U;
    size_t off_got    = off_entry + strlen(s_entry) + 1U;
    size_t off_imp    = off_got + strlen(s_got) + 1U;
    size_t strsz      = off_imp + strlen(s_imp) + 1U;
    assert(strsz < 0x80U);

    memcpy(img + strtab_off + off_needed, needed_name, strlen(needed_name) + 1U);
    memcpy(img + strtab_off + off_entry,  s_entry, strlen(s_entry) + 1U);
    memcpy(img + strtab_off + off_got,    s_got, strlen(s_got) + 1U);
    memcpy(img + strtab_off + off_imp,    s_imp, strlen(s_imp) + 1U);

    /* 4 symbols: UNDEF, app_entry, app_got_dep, imported dep_answer */
    emit_sym(img + symtab_off + 24U * 0U, 0U, 0U, 0U, T_SHN_UNDEF, 0U, 0U);
    emit_sym(img + symtab_off + 24U * 1U, (uint32_t)off_entry,
             T_STB_GLOBAL, T_STT_FUNC, T_SHN_TEXT, 0x0240ULL, 16U);
    emit_sym(img + symtab_off + 24U * 2U, (uint32_t)off_got,
             T_STB_GLOBAL, T_STT_OBJECT, T_SHN_DATA, SO_DATA_VA, 8U);
    emit_sym(img + symtab_off + 24U * 3U, (uint32_t)off_imp,
             T_STB_GLOBAL, T_STT_FUNC, T_SHN_UNDEF, 0U, 0U);

    /* SysV DT_HASH with nbucket=1, nchain=4 */
    put32(img + hash_off + 0U, 1U);
    put32(img + hash_off + 4U, 4U);
    put32(img + hash_off + 8U, 1U);  /* bucket[0] -> 1 */
    put32(img + hash_off + 12U, 0U);
    put32(img + hash_off + 16U, 2U);
    put32(img + hash_off + 20U, 3U);
    put32(img + hash_off + 24U, 0U);

    /* Relocation: write resolved `dep_answer` into GOT slot at 0x1000 */
    emit_rela(img + rela_off, SO_DATA_VA, 3U, T_R_X86_64_GLOB_DAT, 0);

    /* Code stub at 0x0240: ret */
    img[0x0240U] = 0xc3U;

    /* Dynamic entries */
    uint8_t *d = img + dyn_off;
    emit_dyn(d, T_DT_NEEDED, off_needed); d += 16U;
    emit_dyn(d, T_DT_STRTAB, strtab_off); d += 16U;
    emit_dyn(d, T_DT_STRSZ, strsz);       d += 16U;
    emit_dyn(d, T_DT_SYMTAB, symtab_off); d += 16U;
    emit_dyn(d, T_DT_SYMENT, 24U);        d += 16U;
    emit_dyn(d, T_DT_HASH, hash_off);     d += 16U;
    emit_dyn(d, T_DT_RELA, rela_off);     d += 16U;
    emit_dyn(d, T_DT_RELASZ, 24U);        d += 16U;
    emit_dyn(d, T_DT_RELAENT, 24U);       d += 16U;
    emit_dyn(d, T_DT_NULL, 0U);           d += 16U;
    size_t dyn_sz = (size_t)(d - (img + dyn_off));

    emit_ehdr(img, 3U);
    emit_phdr(img + 64U + 56U * 0U, T_PT_LOAD, T_PF_R | T_PF_X,
              0U, SO_CODE_VA, SO_PAGE, SO_PAGE, SO_PAGE);
    emit_phdr(img + 64U + 56U * 1U, T_PT_LOAD, T_PF_R | T_PF_W,
              SO_PAGE, SO_DATA_VA, SO_PAGE, SO_PAGE, SO_PAGE);
    emit_phdr(img + 64U + 56U * 2U, T_PT_DYNAMIC, T_PF_R,
              dyn_off, dyn_off, dyn_sz, dyn_sz, 8U);
    return SO_IMAGE_SIZE;
}

/* Build a strict-W^X violating ELF64 image (PF_R | PF_W | PF_X). */
static size_t build_wxe_so(uint8_t *img, size_t cap) {
    assert(cap >= SO_PAGE);
    memset(img, 0, SO_PAGE);
    emit_ehdr(img, 2U);
    emit_phdr(img + 64U + 56U * 0U, T_PT_LOAD, T_PF_R | T_PF_W | T_PF_X,
              0U, 0U, SO_PAGE, SO_PAGE, SO_PAGE);
    emit_phdr(img + 64U + 56U * 1U, T_PT_DYNAMIC, T_PF_R,
              0x200U, 0x200U, 16U, 16U, 8U);
    emit_dyn(img + 0x200U, T_DT_NULL, 0U);
    return SO_PAGE;
}

/* --------------------------------------------------------------------------
 * Deterministic mock PAL (Packages/1, VfsScope, DualCodeWx/CodeRx, RW pages)
 * -------------------------------------------------------------------------- */

#define MOCK_PKG_MAX_BLOBS    8U
#define MOCK_PKG_MAX_HANDLES  16U
#define MOCK_VFS_MAX_NODES    8U
#define MOCK_VFS_MAX_FDS      16U
#define MOCK_BLOB_CAP         (16U * 1024U)
#define MOCK_CODE_MAX         16U
#define MOCK_DATA_MAX         16U

typedef struct mock_pkg_blob {
    bool     used;
    uint64_t hash_hi;
    uint64_t hash_lo;
    uint8_t *data;
    size_t   size;
} mock_pkg_blob_t;

typedef struct mock_pkg_handle {
    bool     used;
    uint64_t cap;
    size_t   blob_idx;
} mock_pkg_handle_t;

typedef struct mock_vfs_node {
    bool     used;
    bool     is_dir;
    char     rel_path[128];
    uint8_t *data;
    size_t   size;
} mock_vfs_node_t;

typedef struct mock_vfs_fd {
    bool     used;
    uint64_t cap;
    size_t   node_idx;
    uint32_t rights;
} mock_vfs_fd_t;

typedef struct mock_code_reg {
    bool     active;
    bool     sealed;
    bool     freed;
    int64_t  region_id;
    uint8_t *buf;
    size_t   size;
    int      writes_before_seal;
    int      writes_after_seal;
} mock_code_reg_t;

typedef struct mock_data_reg {
    bool     active;
    bool     freed;
    uint8_t *buf;
    size_t   page_count;
} mock_data_reg_t;

typedef struct mock_env {
    rbt_pal_tls_t     tls;

    /* Packages/1 */
    uint64_t          pkg_cap;
    bool              pkg_revoked;
    mock_pkg_blob_t   pkg_blobs[MOCK_PKG_MAX_BLOBS];
    mock_pkg_handle_t pkg_handles[MOCK_PKG_MAX_HANDLES];
    int               pkg_open_count;
    int               pkg_close_count;

    /* VfsScope */
    uint64_t          vfs_cap;
    bool              vfs_revoked;
    mock_vfs_node_t   vfs_nodes[MOCK_VFS_MAX_NODES];
    mock_vfs_fd_t     vfs_fds[MOCK_VFS_MAX_FDS];
    int               vfs_open_count;
    int               vfs_close_count;

    /* DualCodeWx -> immutable CodeRx & RW pages */
    mock_code_reg_t   code[MOCK_CODE_MAX];
    size_t            code_count;
    int64_t           next_region_id;
    int               seal_count;
    bool              fail_seal;
    bool              fail_alloc_data;
    bool              saw_non_rw_prot;

    mock_data_reg_t   data[MOCK_DATA_MAX];
    size_t            data_count;
    int               alloc_data_count;
    int               free_data_count;
} mock_env_t;

static void mock_env_init(mock_env_t *e) {
    memset(e, 0, sizeof(*e));
    e->tls.self = &e->tls;
    e->pkg_cap = RBT_PAL_PKG_CAP_DEFAULT;
    e->vfs_cap = RBT_PAL_VFS_CAP_DEFAULT;
    e->next_region_id = 10;
}

static void mock_env_destroy(mock_env_t *e) {
    for (size_t i = 0U; i < MOCK_PKG_MAX_BLOBS; i++) {
        free(e->pkg_blobs[i].data);
        e->pkg_blobs[i].data = NULL;
    }
    for (size_t i = 0U; i < MOCK_VFS_MAX_NODES; i++) {
        free(e->vfs_nodes[i].data);
        e->vfs_nodes[i].data = NULL;
    }
    for (size_t i = 0U; i < e->code_count; i++) {
        /* Mock backing memory reclaimed only at test teardown. */
        free(e->code[i].buf);
        e->code[i].buf = NULL;
    }
    for (size_t i = 0U; i < e->data_count; i++) {
        if (!e->data[i].freed) {
            free(e->data[i].buf);
            e->data[i].buf = NULL;
        }
    }
}

static void mock_set_err(mock_env_t *e, int err) {
    e->tls.err = err;
}

static void mock_add_pkg_blob(mock_env_t *e, uint64_t hi, uint64_t lo,
                              const uint8_t *data, size_t size) {
    assert(size <= MOCK_BLOB_CAP);
    for (size_t i = 0U; i < MOCK_PKG_MAX_BLOBS; i++) {
        if (!e->pkg_blobs[i].used) {
            uint8_t *copy = (uint8_t *)malloc(size);
            assert(copy != NULL);
            memcpy(copy, data, size);
            e->pkg_blobs[i].used = true;
            e->pkg_blobs[i].hash_hi = hi;
            e->pkg_blobs[i].hash_lo = lo;
            e->pkg_blobs[i].data = copy;
            e->pkg_blobs[i].size = size;
            return;
        }
    }
    assert(0 && "pkg blob table full");
}

static void mock_add_vfs_file(mock_env_t *e, const char *rel_path,
                              const uint8_t *data, size_t size) {
    assert(size <= MOCK_BLOB_CAP);
    for (size_t i = 0U; i < MOCK_VFS_MAX_NODES; i++) {
        if (!e->vfs_nodes[i].used) {
            uint8_t *copy = (uint8_t *)malloc(size);
            assert(copy != NULL);
            memcpy(copy, data, size);
            e->vfs_nodes[i].used = true;
            e->vfs_nodes[i].is_dir = false;
            size_t len = strlen(rel_path);
            assert(len < sizeof(e->vfs_nodes[i].rel_path));
            memcpy(e->vfs_nodes[i].rel_path, rel_path, len + 1U);
            e->vfs_nodes[i].data = copy;
            e->vfs_nodes[i].size = size;
            return;
        }
    }
    assert(0 && "vfs node table full");
}

/* Mock rbt_pal_backend_t hooks */
static int *mp_get_errno(void *u) {
    return &((mock_env_t *)u)->tls.err;
}

static int64_t mp_pkg_open_asset(void *u, uint64_t pkg_cap,
                                 uint64_t hash_hi, uint64_t hash_lo,
                                 uint64_t *out_size) {
    mock_env_t *e = (mock_env_t *)u;
    if (pkg_cap != e->pkg_cap) {
        mock_set_err(e, RBT_EPERM);
        return -1;
    }
    if (e->pkg_revoked) {
        mock_set_err(e, RBT_EREVOKED);
        return -1;
    }
    for (size_t i = 0U; i < MOCK_PKG_MAX_BLOBS; i++) {
        mock_pkg_blob_t *b = &e->pkg_blobs[i];
        if (b->used && b->hash_hi == hash_hi && b->hash_lo == hash_lo) {
            for (size_t h = 0U; h < MOCK_PKG_MAX_HANDLES; h++) {
                if (!e->pkg_handles[h].used) {
                    e->pkg_handles[h].used = true;
                    e->pkg_handles[h].cap = pkg_cap;
                    e->pkg_handles[h].blob_idx = i;
                    e->pkg_open_count++;
                    *out_size = (uint64_t)b->size;
                    return (int64_t)(h + 1U);
                }
            }
            mock_set_err(e, RBT_ENOMEM);
            return -1;
        }
    }
    mock_set_err(e, RBT_ENOENT);
    return -1;
}

static int64_t mp_pkg_read_asset(void *u, int64_t handle, uint64_t offset,
                                 void *dst, size_t len) {
    mock_env_t *e = (mock_env_t *)u;
    if (handle <= 0 || (size_t)handle > MOCK_PKG_MAX_HANDLES) {
        mock_set_err(e, RBT_EINVAL);
        return -1;
    }
    mock_pkg_handle_t *ph = &e->pkg_handles[handle - 1];
    if (!ph->used || ph->cap != e->pkg_cap) {
        mock_set_err(e, RBT_ENOENT);
        return -1;
    }
    mock_pkg_blob_t *b = &e->pkg_blobs[ph->blob_idx];
    if (offset >= (uint64_t)b->size) {
        return 0;
    }
    size_t avail = b->size - (size_t)offset;
    size_t take = len < avail ? len : avail;
    memcpy(dst, b->data + (size_t)offset, take);
    return (int64_t)take;
}

static int mp_pkg_close_asset(void *u, int64_t handle) {
    mock_env_t *e = (mock_env_t *)u;
    if (handle <= 0 || (size_t)handle > MOCK_PKG_MAX_HANDLES) {
        mock_set_err(e, RBT_EINVAL);
        return -1;
    }
    mock_pkg_handle_t *ph = &e->pkg_handles[handle - 1];
    if (!ph->used) {
        mock_set_err(e, RBT_ENOENT);
        return -1;
    }
    ph->used = false;
    e->pkg_close_count++;
    return 0;
}

static int find_vfs_node(const mock_env_t *e, const char *rel, size_t len) {
    for (size_t i = 0U; i < MOCK_VFS_MAX_NODES; i++) {
        if (e->vfs_nodes[i].used &&
            strlen(e->vfs_nodes[i].rel_path) == len &&
            memcmp(e->vfs_nodes[i].rel_path, rel, len) == 0) {
            return (int)i;
        }
    }
    return -1;
}

static int mp_vfs_stat(void *u, uint64_t vfs_cap,
                       const char *rel_path, size_t path_len,
                       rbt_pal_vfs_stat_t *out_stat) {
    mock_env_t *e = (mock_env_t *)u;
    if (vfs_cap != e->vfs_cap) {
        mock_set_err(e, RBT_EPERM);
        return -1;
    }
    if (e->vfs_revoked) {
        mock_set_err(e, RBT_EREVOKED);
        return -1;
    }
    int idx = find_vfs_node(e, rel_path, path_len);
    if (idx < 0) {
        mock_set_err(e, RBT_ENOENT);
        return -1;
    }
    out_stat->is_dir = e->vfs_nodes[idx].is_dir ? 1U : 0U;
    out_stat->reserved = 0U;
    out_stat->size = (int64_t)e->vfs_nodes[idx].size;
    return 0;
}

static int64_t mp_vfs_open(void *u, uint64_t vfs_cap,
                           const char *rel_path, size_t path_len,
                           uint32_t open_rights) {
    mock_env_t *e = (mock_env_t *)u;
    if (vfs_cap != e->vfs_cap) {
        mock_set_err(e, RBT_EPERM);
        return -1;
    }
    if (e->vfs_revoked) {
        mock_set_err(e, RBT_EREVOKED);
        return -1;
    }
    int idx = find_vfs_node(e, rel_path, path_len);
    if (idx < 0) {
        mock_set_err(e, RBT_ENOENT);
        return -1;
    }
    for (size_t i = 0U; i < MOCK_VFS_MAX_FDS; i++) {
        if (!e->vfs_fds[i].used) {
            e->vfs_fds[i].used = true;
            e->vfs_fds[i].cap = vfs_cap;
            e->vfs_fds[i].node_idx = (size_t)idx;
            e->vfs_fds[i].rights = open_rights;
            e->vfs_open_count++;
            return (int64_t)(i + 1U);
        }
    }
    mock_set_err(e, RBT_ENOMEM);
    return -1;
}

static int64_t mp_vfs_read(void *u, uint64_t vfs_cap, int64_t fd,
                           uint64_t offset, void *dst, size_t len) {
    mock_env_t *e = (mock_env_t *)u;
    if (vfs_cap != e->vfs_cap || fd <= 0 || (size_t)fd > MOCK_VFS_MAX_FDS) {
        mock_set_err(e, RBT_EINVAL);
        return -1;
    }
    mock_vfs_fd_t *vf = &e->vfs_fds[fd - 1];
    if (!vf->used || vf->cap != vfs_cap || (vf->rights & RBT_VFS_RIGHT_READ) == 0U) {
        mock_set_err(e, RBT_EACCES);
        return -1;
    }
    mock_vfs_node_t *n = &e->vfs_nodes[vf->node_idx];
    if (offset >= (uint64_t)n->size) {
        return 0;
    }
    size_t avail = n->size - (size_t)offset;
    size_t take = len < avail ? len : avail;
    memcpy(dst, n->data + (size_t)offset, take);
    return (int64_t)take;
}

static int mp_vfs_close(void *u, uint64_t vfs_cap, int64_t fd) {
    mock_env_t *e = (mock_env_t *)u;
    if (vfs_cap != e->vfs_cap || fd <= 0 || (size_t)fd > MOCK_VFS_MAX_FDS) {
        mock_set_err(e, RBT_EINVAL);
        return -1;
    }
    mock_vfs_fd_t *vf = &e->vfs_fds[fd - 1];
    if (!vf->used) {
        mock_set_err(e, RBT_ENOENT);
        return -1;
    }
    vf->used = false;
    e->vfs_close_count++;
    return 0;
}

/* Mock rbt_dl_pal_mem_ops_t hooks */
static void *mm_alloc_pages(void *u, uint64_t hint_va,
                            size_t page_count, uint32_t prot) {
    (void)hint_va;
    mock_env_t *e = (mock_env_t *)u;
    if (prot != RBT_PROT_READWRITE) {
        e->saw_non_rw_prot = true;
        mock_set_err(e, RBT_EINVAL);
        return NULL;
    }
    if (e->fail_alloc_data) {
        mock_set_err(e, RBT_ENOMEM);
        return NULL;
    }
    if (e->data_count >= MOCK_DATA_MAX || page_count == 0U) {
        mock_set_err(e, RBT_ENOMEM);
        return NULL;
    }
    uint8_t *buf = (uint8_t *)calloc(page_count, RBT_DL_PAGE_SIZE);
    if (buf == NULL) {
        mock_set_err(e, RBT_ENOMEM);
        return NULL;
    }
    e->data[e->data_count].active = true;
    e->data[e->data_count].freed = false;
    e->data[e->data_count].buf = buf;
    e->data[e->data_count].page_count = page_count;
    e->data_count++;
    e->alloc_data_count++;
    return buf;
}

static int mm_free_pages(void *u, void *addr, size_t page_count) {
    mock_env_t *e = (mock_env_t *)u;
    for (size_t i = 0U; i < e->data_count; i++) {
        if (e->data[i].active && !e->data[i].freed &&
            e->data[i].buf == addr &&
            e->data[i].page_count == page_count) {
            free(e->data[i].buf);
            e->data[i].buf = NULL;
            e->data[i].freed = true;
            e->free_data_count++;
            return 0;
        }
    }
    /* Must never be invoked with a CodeRx address! */
    assert(0 && "free_pages called on unknown or CodeRx address");
    mock_set_err(e, RBT_EINVAL);
    return -1;
}

static mock_code_reg_t *find_code_reg(mock_env_t *e, int64_t region_id) {
    for (size_t i = 0U; i < e->code_count; i++) {
        if (e->code[i].active && e->code[i].region_id == region_id) {
            return &e->code[i];
        }
    }
    return NULL;
}

static int64_t mm_alloc_dual_code(void *u, uint64_t hint_va,
                                  size_t page_count, uint64_t *out_va) {
    (void)hint_va;
    mock_env_t *e = (mock_env_t *)u;
    if (e->code_count >= MOCK_CODE_MAX || page_count == 0U || out_va == NULL) {
        mock_set_err(e, RBT_ENOMEM);
        return -1;
    }
    size_t bytes = page_count * RBT_DL_PAGE_SIZE;
    uint8_t *buf = (uint8_t *)calloc(1U, bytes);
    if (buf == NULL) {
        mock_set_err(e, RBT_ENOMEM);
        return -1;
    }
    int64_t rid = e->next_region_id++;
    mock_code_reg_t *r = &e->code[e->code_count++];
    r->active = true;
    r->sealed = false;
    r->freed = false;
    r->region_id = rid;
    r->buf = buf;
    r->size = bytes;
    *out_va = (uint64_t)(uintptr_t)buf;
    return rid;
}

static int mm_write_dual_code(void *u, int64_t region_id, uint64_t offset,
                              const void *src, size_t len) {
    mock_env_t *e = (mock_env_t *)u;
    mock_code_reg_t *r = find_code_reg(e, region_id);
    if (r == NULL) {
        mock_set_err(e, RBT_ENOENT);
        return -1;
    }
    if (r->sealed) {
        r->writes_after_seal++;
        mock_set_err(e, RBT_EACCES);
        return -1;
    }
    if (offset > (uint64_t)r->size || len > r->size - (size_t)offset) {
        mock_set_err(e, RBT_EINVAL);
        return -1;
    }
    if (len > 0U) {
        memcpy(r->buf + (size_t)offset, src, len);
    }
    r->writes_before_seal++;
    return 0;
}

static int mm_seal_code_rx(void *u, int64_t region_id) {
    mock_env_t *e = (mock_env_t *)u;
    mock_code_reg_t *r = find_code_reg(e, region_id);
    if (r == NULL) {
        mock_set_err(e, RBT_ENOENT);
        return -1;
    }
    if (r->sealed || e->fail_seal) {
        mock_set_err(e, RBT_EACCES);
        return -1;
    }
    r->sealed = true;
    e->seal_count++;
    return 0;
}

static rbt_pal_backend_t make_pal_backend(mock_env_t *e) {
    rbt_pal_backend_t b;
    memset(&b, 0, sizeof(b));
    b.user            = e;
    b.get_errno       = mp_get_errno;
    b.pkg_open_asset  = mp_pkg_open_asset;
    b.pkg_read_asset  = mp_pkg_read_asset;
    b.pkg_close_asset = mp_pkg_close_asset;
    b.vfs_open        = mp_vfs_open;
    b.vfs_read        = mp_vfs_read;
    b.vfs_stat        = mp_vfs_stat;
    b.vfs_close       = mp_vfs_close;
    return b;
}

static rbt_dl_pal_mem_ops_t make_mem_ops(mock_env_t *e) {
    rbt_dl_pal_mem_ops_t m;
    memset(&m, 0, sizeof(m));
    m.user            = e;
    m.alloc_pages     = mm_alloc_pages;
    m.free_pages      = mm_free_pages;
    m.alloc_dual_code = mm_alloc_dual_code;
    m.write_dual_code = mm_write_dual_code;
    m.seal_code_rx    = mm_seal_code_rx;
    return m;
}

/* --------------------------------------------------------------------------
 * Test cases
 * -------------------------------------------------------------------------- */

static void test_dl_pal_init_validation(void) {
    mock_env_t env;
    mock_env_init(&env);
    rbt_pal_backend_t pal = make_pal_backend(&env);
    rbt_dl_pal_mem_ops_t mem = make_mem_ops(&env);

    rbt_posix_ctx_t posix;
    assert(rbt_posix_init(&posix, NULL) == 0);

    rbt_dl_pal_ctx_t dl_pal;
    assert(rbt_dl_pal_init(NULL, &posix, &pal, &mem, NULL) == RBT_DL_ERR_INVAL);
    assert(rbt_dl_pal_init(&dl_pal, NULL, &pal, &mem, NULL) == RBT_DL_ERR_INVAL);
    /* Under -DRBT_PAL_HOST_MOCK, default backend/mem_ops are NULL. */
    assert(rbt_dl_pal_init(&dl_pal, &posix, NULL, &mem, NULL) == RBT_DL_ERR_INVAL);
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, NULL, NULL) == RBT_DL_ERR_INVAL);

    /* Reject malformed library search directories. */
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, "usr/lib") == RBT_DL_ERR_INVAL);
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, "/usr/../lib") == RBT_DL_ERR_INVAL);
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, "/usr/./lib") == RBT_DL_ERR_INVAL);
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, "/usr\\lib") == RBT_DL_ERR_INVAL);
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, "/usr//lib") == RBT_DL_ERR_INVAL);

    /* NULL ops returned for NULL ctx must be rejected by rbt_dl_init. */
    rbt_dl_ops_t empty_ops = rbt_dl_pal_ops(NULL);
    rbt_dl_ctx_t dl;
    assert(rbt_dl_init(&dl, &empty_ops, NULL, 0U) == RBT_DL_ERR_INVAL);

    /* Valid default lib_dir and normalized trailing slash. */
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, NULL) == RBT_DL_OK);
    assert(strcmp(dl_pal.lib_dir, RBT_DL_PAL_DEFAULT_LIB_DIR) == 0);
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, "/usr/lib/") == RBT_DL_OK);
    assert(strcmp(dl_pal.lib_dir, "/usr/lib") == 0);

    rbt_posix_destroy(&posix);
    mock_env_destroy(&env);
}

static void test_dl_pal_pkg_open_dep_sym_close(void) {
    mock_env_t env;
    mock_env_init(&env);
    rbt_pal_backend_t pal = make_pal_backend(&env);
    rbt_dl_pal_mem_ops_t mem = make_mem_ops(&env);

    rbt_posix_ctx_t posix;
    assert(rbt_posix_init(&posix, NULL) == 0);

    /* Mount read-only Packages/1 capability at /usr/lib. */
    rbt_pal_pkg_adapter_t pkg;
    assert(rbt_pal_pkg_adapter_init(&pkg, &pal, env.pkg_cap) == 0);
    assert(rbt_posix_mount_pal_pkg(&posix, "/usr/lib", &pkg) == 0);

    uint8_t dep_img[SO_IMAGE_SIZE];
    uint8_t app_img[SO_IMAGE_SIZE];
    size_t dep_sz = build_libdep_so(dep_img, sizeof(dep_img));
    size_t app_sz = build_libapp_so(app_img, sizeof(app_img), "libdep.so");

    mock_add_pkg_blob(&env, 0x1111ULL, 0x2222ULL, dep_img, dep_sz);
    mock_add_pkg_blob(&env, 0x3333ULL, 0x4444ULL, app_img, app_sz);
    assert(rbt_pal_pkg_adapter_register(&pkg, "libdep.so", 0x1111ULL, 0x2222ULL) == 0);
    assert(rbt_pal_pkg_adapter_register(&pkg, "libapp.so", 0x3333ULL, 0x4444ULL) == 0);

    /* Confirm Packages/1 mount strictly enforces RO. */
    assert(rbt_posix_open(&posix, "/usr/lib/libdep.so", RBT_O_WRONLY, 0U) == -1);
    assert(rbt_posix_errno(&posix) == EROFS);

    rbt_dl_pal_ctx_t dl_pal;
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, NULL) == RBT_DL_OK);
    rbt_dl_ops_t ops = rbt_dl_pal_ops(&dl_pal);

    rbt_dl_ctx_t dl;
    assert(rbt_dl_init(&dl, &ops, NULL, 0U) == RBT_DL_OK);

    rbt_dl_handle_t h = rbt_dl_open(&dl, "libapp.so");
    assert(h != NULL);
    assert(rbt_dl_error(&dl) == NULL);

    /* Both libdep.so and libapp.so must have sealed CodeRx regions. */
    assert(env.seal_count == 2);
    assert(env.code_count == 2U);
    assert(env.alloc_data_count == 2);
    assert(env.free_data_count == 0);
    assert(!env.saw_non_rw_prot);
    assert(env.pkg_open_count == env.pkg_close_count);

    for (size_t i = 0U; i < env.code_count; i++) {
        assert(env.code[i].sealed);
        assert(!env.code[i].freed);
        assert(env.code[i].writes_before_seal > 0);
        assert(env.code[i].writes_after_seal == 0);
    }

    /* Post-seal writes through write_dual_code must be rejected. */
    uint8_t byte = 0x90U;
    assert(ops.write_dual_code(ops.ctx, (uint64_t)env.code[0].region_id,
                               0U, &byte, 1U) < 0);
    assert(env.code[0].writes_after_seal == 1);

    /* Resolve exported and transitive dependency symbols via rbt_dl_sym. */
    void *app_entry = rbt_dl_sym(&dl, h, "app_entry");
    void *app_got   = rbt_dl_sym(&dl, h, "app_got_dep");
    void *dep_ans   = rbt_dl_sym(&dl, h, "dep_answer");
    void *dep_state = rbt_dl_sym(&dl, h, "dep_state");
    assert(app_entry != NULL);
    assert(app_got != NULL);
    assert(dep_ans != NULL);
    assert(dep_state != NULL);

    /* Verify R_X86_64_GLOB_DAT relocated app_got_dep -> dep_answer! */
    uint64_t got_val = get64((const uint8_t *)app_got);
    assert(got_val == (uint64_t)(uintptr_t)dep_ans);
    assert(get64((const uint8_t *)dep_state) == 42ULL);

    /* Confirm app_entry (code[0]) and dep_answer (code[1]) lie inside sealed CodeRx buffers. */
    uint64_t app_va = (uint64_t)(uintptr_t)app_entry;
    uint64_t dep_va = (uint64_t)(uintptr_t)dep_ans;
    uint64_t c0_lo = (uint64_t)(uintptr_t)env.code[0].buf;
    uint64_t c0_hi = c0_lo + env.code[0].size;
    uint64_t c1_lo = (uint64_t)(uintptr_t)env.code[1].buf;
    uint64_t c1_hi = c1_lo + env.code[1].size;
    assert(app_va >= c0_lo && app_va < c0_hi);
    assert(dep_va >= c1_lo && dep_va < c1_hi);

    /* Close: RW data pages freed, immutable CodeRx untouched. */
    assert(rbt_dl_close(&dl, h) == RBT_DL_OK);
    assert(env.free_data_count == env.alloc_data_count);
    for (size_t i = 0U; i < env.data_count; i++) {
        assert(env.data[i].freed);
    }
    for (size_t i = 0U; i < env.code_count; i++) {
        assert(env.code[i].sealed);
        assert(!env.code[i].freed);
        assert(env.code[i].buf != NULL);
    }
    /* First instruction of dep_answer (mov eax, 42) remains intact in CodeRx. */
    assert(env.code[1].buf[0x0200U] == 0xb8U);
    assert(env.code[1].buf[0x0201U] == 0x2aU);

    rbt_posix_destroy(&posix);
    mock_env_destroy(&env);
}

static void test_dl_pal_traversal_and_security(void) {
    mock_env_t env;
    mock_env_init(&env);
    rbt_pal_backend_t pal = make_pal_backend(&env);
    rbt_dl_pal_mem_ops_t mem = make_mem_ops(&env);

    rbt_posix_ctx_t posix;
    assert(rbt_posix_init(&posix, NULL) == 0);

    rbt_pal_pkg_adapter_t pkg;
    assert(rbt_pal_pkg_adapter_init(&pkg, &pal, env.pkg_cap) == 0);
    assert(rbt_posix_mount_pal_pkg(&posix, "/usr/lib", &pkg) == 0);

    /* Place a valid .so outside /usr/lib to prove traversal cannot reach it. */
    uint8_t secret_img[SO_IMAGE_SIZE];
    size_t secret_sz = build_libdep_so(secret_img, sizeof(secret_img));
    assert(rbt_vfs_mount_virtfile(&posix, "/secret.so", secret_img, secret_sz) == 0);

    uint8_t wxe_img[SO_PAGE];
    size_t wxe_sz = build_wxe_so(wxe_img, sizeof(wxe_img));
    mock_add_pkg_blob(&env, 0xAAAAULL, 0xBBBBULL, wxe_img, wxe_sz);
    assert(rbt_pal_pkg_adapter_register(&pkg, "libwxe.so", 0xAAAAULL, 0xBBBBULL) == 0);

    rbt_dl_pal_ctx_t dl_pal;
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, NULL) == RBT_DL_OK);
    rbt_dl_ops_t ops = rbt_dl_pal_ops(&dl_pal);
    rbt_dl_ctx_t dl;
    assert(rbt_dl_init(&dl, &ops, NULL, 0U) == RBT_DL_OK);

    /* Path traversal and malformed sonames must fail before touching Packages/1. */
    const char *bad_names[] = {
        "../secret.so",
        "../../secret.so",
        "sub/../libwxe.so",
        "/secret.so",
        "/usr/lib/libwxe.so",
        "./libwxe.so",
        "libwxe.so/",
        "a//b.so",
        "a\\b.so",
        "lib\nbad.so",
        ""
    };
    for (size_t i = 0U; i < sizeof(bad_names) / sizeof(bad_names[0]); i++) {
        assert(rbt_dl_open(&dl, bad_names[i]) == NULL);
        assert(rbt_dl_error(&dl) != NULL);
    }
    assert(env.pkg_open_count == 0);

    /* Missing library fails cleanly. */
    assert(rbt_dl_open(&dl, "libmissing.so") == NULL);
    assert(rbt_dl_error(&dl) != NULL);
    assert(env.pkg_open_count == env.pkg_close_count);

    /* Strict W^X violation (PF_W | PF_X) rejected without sealing or leaking. */
    assert(rbt_dl_open(&dl, "libwxe.so") == NULL);
    assert(rbt_dl_error(&dl) != NULL);
    assert(env.seal_count == 0);
    assert(env.alloc_data_count == env.free_data_count);
    assert(env.pkg_open_count == env.pkg_close_count);

    /* Revoked Packages/1 capability fails cleanly. */
    mock_add_pkg_blob(&env, 0x5555ULL, 0x6666ULL, secret_img, secret_sz);
    assert(rbt_pal_pkg_adapter_register(&pkg, "libdep.so", 0x5555ULL, 0x6666ULL) == 0);
    env.pkg_revoked = true;
    assert(rbt_dl_open(&dl, "libdep.so") == NULL);
    assert(rbt_dl_error(&dl) != NULL);
    assert(env.seal_count == 0);
    assert(env.pkg_open_count == env.pkg_close_count);

    rbt_posix_destroy(&posix);
    mock_env_destroy(&env);
}

static void test_dl_pal_vfs_scope_and_refcount(void) {
    mock_env_t env;
    mock_env_init(&env);
    rbt_pal_backend_t pal = make_pal_backend(&env);
    rbt_dl_pal_mem_ops_t mem = make_mem_ops(&env);

    rbt_posix_ctx_t posix;
    assert(rbt_posix_init(&posix, NULL) == 0);

    /* Mount read-only VfsScope capability at /opt/lib. */
    rbt_pal_vfs_adapter_t vfs;
    assert(rbt_pal_vfs_adapter_init(&vfs, &pal, env.vfs_cap) == 0);
    assert(rbt_posix_mount_pal_vfs(&posix, "/opt/lib", true, &vfs) == 0);

    uint8_t dep_img[SO_IMAGE_SIZE];
    uint8_t app_img[SO_IMAGE_SIZE];
    size_t dep_sz = build_libdep_so(dep_img, sizeof(dep_img));
    size_t app_sz = build_libapp_so(app_img, sizeof(app_img), "libdep.so");
    mock_add_vfs_file(&env, "libdep.so", dep_img, dep_sz);
    mock_add_vfs_file(&env, "libapp.so", app_img, app_sz);

    rbt_dl_pal_ctx_t dl_pal;
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, "/opt/lib") == RBT_DL_OK);
    rbt_dl_ops_t ops = rbt_dl_pal_ops(&dl_pal);
    rbt_dl_ctx_t dl;
    assert(rbt_dl_init(&dl, &ops, NULL, 0U) == RBT_DL_OK);

    /* Open twice: refcount == 2. */
    rbt_dl_handle_t h1 = rbt_dl_open(&dl, "libapp.so");
    rbt_dl_handle_t h2 = rbt_dl_open(&dl, "libapp.so");
    assert(h1 != NULL && h1 == h2);
    assert(env.seal_count == 2);
    assert(env.alloc_data_count == 2);
    assert(env.free_data_count == 0);
    assert(env.vfs_open_count == env.vfs_close_count);

    /* Traversal rejected on VfsScope too. */
    assert(rbt_dl_open(&dl, "../secret.so") == NULL);
    assert(rbt_dl_error(&dl) != NULL);

    /* First close keeps RW pages mapped; second frees RW data, leaves CodeRx. */
    assert(rbt_dl_close(&dl, h1) == RBT_DL_OK);
    assert(env.free_data_count == 0);
    assert(rbt_dl_close(&dl, h2) == RBT_DL_OK);
    assert(env.free_data_count == 2);
    for (size_t i = 0U; i < env.code_count; i++) {
        assert(env.code[i].sealed && !env.code[i].freed);
    }

    rbt_posix_destroy(&posix);
    mock_env_destroy(&env);
}

static void test_dl_pal_error_rollback(void) {
    mock_env_t env;
    mock_env_init(&env);
    rbt_pal_backend_t pal = make_pal_backend(&env);
    rbt_dl_pal_mem_ops_t mem = make_mem_ops(&env);

    rbt_posix_ctx_t posix;
    assert(rbt_posix_init(&posix, NULL) == 0);
    rbt_pal_pkg_adapter_t pkg;
    assert(rbt_pal_pkg_adapter_init(&pkg, &pal, env.pkg_cap) == 0);
    assert(rbt_posix_mount_pal_pkg(&posix, "/usr/lib", &pkg) == 0);

    uint8_t dep_img[SO_IMAGE_SIZE];
    size_t dep_sz = build_libdep_so(dep_img, sizeof(dep_img));
    mock_add_pkg_blob(&env, 0x7777ULL, 0x8888ULL, dep_img, dep_sz);
    assert(rbt_pal_pkg_adapter_register(&pkg, "libdep.so", 0x7777ULL, 0x8888ULL) == 0);

    rbt_dl_pal_ctx_t dl_pal;
    assert(rbt_dl_pal_init(&dl_pal, &posix, &pal, &mem, NULL) == RBT_DL_OK);
    rbt_dl_ops_t ops = rbt_dl_pal_ops(&dl_pal);
    rbt_dl_ctx_t dl;
    assert(rbt_dl_init(&dl, &ops, NULL, 0U) == RBT_DL_OK);

    /* Data allocation failure fails cleanly with zero leaks. */
    env.fail_alloc_data = true;
    assert(rbt_dl_open(&dl, "libdep.so") == NULL);
    assert(rbt_dl_error(&dl) != NULL);
    assert(env.seal_count == 0);
    assert(env.alloc_data_count == env.free_data_count);
    assert(env.pkg_open_count == env.pkg_close_count);

    /* Seal failure rolls back RW data cleanly without returning a handle. */
    env.fail_alloc_data = false;
    env.fail_seal = true;
    assert(rbt_dl_open(&dl, "libdep.so") == NULL);
    assert(rbt_dl_error(&dl) != NULL);
    assert(env.seal_count == 0);
    assert(env.alloc_data_count == 1);
    assert(env.free_data_count == 1);
    assert(env.pkg_open_count == env.pkg_close_count);

    rbt_posix_destroy(&posix);
    mock_env_destroy(&env);
}

int main(void) {
    RUN_TEST(test_dl_pal_init_validation);
    RUN_TEST(test_dl_pal_pkg_open_dep_sym_close);
    RUN_TEST(test_dl_pal_traversal_and_security);
    RUN_TEST(test_dl_pal_vfs_scope_and_refcount);
    RUN_TEST(test_dl_pal_error_rollback);
    printf("All %d rbt_dl_pal tests passed.\n", g_passed);
    return 0;
}
