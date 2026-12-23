/* Host C11 unit tests for user/libc/rbt_musl_dl.{h,c}.
 *
 * Verifies:
 *   1. Unbound fail-closed dlopen/dlsym/dlclose/dlerror semantics.
 *   2. Weak rbt_musl_get_host_syms() override -> dlopen(NULL) / dlsym(NULL).
 *   3. Capability-namespace loading from /pkg and /usr/lib and explicit path.
 *   4. Strict W^X enforcement: RWX PT_LOAD rejected, DualCodeWx sealed to CodeRx,
 *      writes after seal denied, sealed CodeRx never freed on dlclose().
 *   5. Host symbol resolution into R_X86_64_GLOB_DAT inside loaded .so.
 *   6. Path traversal rejection (../evil.so).
 */
#include "rbt_musl_dl.h"

#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int g_passed = 0;
#define RUN_TEST(fn) do { fn(); g_passed++; printf("[PASS] %s\n", #fn); } while (0)

/* Strong override of weak rbt_musl_get_host_syms() */
static uint64_t host_helper_stub(uint64_t x) { return x + 100ULL; }

static const rbt_dl_host_sym_t g_test_host_syms[] = {
    { "host_helper", 0xdeadbeef00001234ULL },
    { "host_fn",     0x0000000000401000ULL },
    { "malloc",      0x0000000000402000ULL },
};

const rbt_dl_host_sym_t *rbt_musl_get_host_syms(size_t *out_count) {
    if (out_count != NULL) {
        *out_count = sizeof(g_test_host_syms) / sizeof(g_test_host_syms[0]);
    }
    return g_test_host_syms;
}

/* --- Minimal ELF64 ET_DYN builder --- */
static void put16(uint8_t *p, uint16_t v) { p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8U); }
static void put32(uint8_t *p, uint32_t v) { put16(p, (uint16_t)v); put16(p + 2U, (uint16_t)(v >> 16U)); }
static void put64(uint8_t *p, uint64_t v) { put32(p, (uint32_t)v); put32(p + 4U, (uint32_t)(v >> 32U)); }
static uint64_t get64(const uint8_t *p) {
    uint64_t lo = (uint64_t)p[0] | ((uint64_t)p[1] << 8U) |
                  ((uint64_t)p[2] << 16U) | ((uint64_t)p[3] << 24U);
    uint64_t hi = (uint64_t)p[4] | ((uint64_t)p[5] << 8U) |
                  ((uint64_t)p[6] << 16U) | ((uint64_t)p[7] << 24U);
    return lo | (hi << 32U);
}

static void emit_ehdr(uint8_t *buf, uint16_t phnum) {
    memset(buf, 0, 64U);
    buf[0] = 0x7fU; buf[1] = 'E'; buf[2] = 'L'; buf[3] = 'F';
    buf[4] = 2U; buf[5] = 1U; buf[6] = 1U;
    put16(buf + 16U, 3U);   /* ET_DYN */
    put16(buf + 18U, 62U);  /* EM_X86_64 */
    put32(buf + 20U, 1U);
    put64(buf + 32U, 64U);
    put16(buf + 52U, 64U);
    put16(buf + 54U, 56U);
    put16(buf + 56U, phnum);
}

static void emit_phdr(uint8_t *buf, uint32_t type, uint32_t flags,
                      uint64_t off, uint64_t va, uint64_t filesz, uint64_t memsz) {
    put32(buf + 0U, type); put32(buf + 4U, flags);
    put64(buf + 8U, off); put64(buf + 16U, va); put64(buf + 24U, va);
    put64(buf + 32U, filesz); put64(buf + 40U, memsz); put64(buf + 48U, 4096ULL);
}

static void emit_dyn(uint8_t *buf, int64_t tag, uint64_t val) {
    put64(buf + 0U, (uint64_t)tag);
    put64(buf + 8U, val);
}

static void emit_sym(uint8_t *buf, uint32_t name, uint8_t bind, uint8_t type,
                     uint16_t shndx, uint64_t val, uint64_t sz) {
    put32(buf + 0U, name);
    buf[4] = (uint8_t)((bind << 4U) | (type & 0x0fU));
    buf[5] = 0U;
    put16(buf + 6U, shndx);
    put64(buf + 8U, val);
    put64(buf + 16U, sz);
}

static void emit_rela(uint8_t *buf, uint64_t off, uint32_t sym, uint32_t rtype, int64_t add) {
    put64(buf + 0U, off);
    put64(buf + 8U, ((uint64_t)sym << 32U) | rtype);
    put64(buf + 16U, (uint64_t)add);
}

static size_t build_ext_so(uint8_t *img, size_t cap, bool bad_rwx) {
    assert(cap >= 8192U);
    memset(img, 0, 8192U);
    if (bad_rwx) {
        emit_ehdr(img, 2U);
        emit_phdr(img + 64U, 1U, 7U, 0U, 0U, 4096U, 4096U); /* PF_R|PF_W|PF_X */
        emit_phdr(img + 120U, 2U, 4U, 0x200U, 0x200U, 16U, 16U);
        emit_dyn(img + 0x200U, 0, 0);
        return 4096U;
    }

    const uint64_t dyn_off = 0x300U, str_off = 0x400U, sym_off = 0x480U;
    const uint64_t hash_off = 0x580U, rela_off = 0x600U;
    const char *s1 = "ext_init";
    const char *s2 = "ext_host_slot";
    const char *s3 = "host_helper";
    size_t o1 = 1U, o2 = o1 + strlen(s1) + 1U, o3 = o2 + strlen(s2) + 1U;
    size_t strsz = o3 + strlen(s3) + 1U;
    memcpy(img + str_off + o1, s1, strlen(s1) + 1U);
    memcpy(img + str_off + o2, s2, strlen(s2) + 1U);
    memcpy(img + str_off + o3, s3, strlen(s3) + 1U);

    emit_sym(img + sym_off + 24U * 0U, 0U, 0U, 0U, 0U, 0U, 0U);
    emit_sym(img + sym_off + 24U * 1U, (uint32_t)o1, 1U, 2U, 1U, 0x200U, 4U);
    emit_sym(img + sym_off + 24U * 2U, (uint32_t)o2, 1U, 1U, 2U, 0x1000U, 8U);
    emit_sym(img + sym_off + 24U * 3U, (uint32_t)o3, 1U, 2U, 0U, 0U, 0U);

    put32(img + hash_off + 0U, 1U);
    put32(img + hash_off + 4U, 4U);
    put32(img + hash_off + 8U, 1U);
    put32(img + hash_off + 12U, 0U);
    put32(img + hash_off + 16U, 2U);
    put32(img + hash_off + 20U, 3U);
    put32(img + hash_off + 24U, 0U);

    emit_rela(img + rela_off, 0x1000U, 3U, 6U /* R_X86_64_GLOB_DAT */, 0);
    img[0x200U] = 0xc3U;

    uint8_t *d = img + dyn_off;
    emit_dyn(d, 5, str_off);  d += 16U;
    emit_dyn(d, 10, strsz);   d += 16U;
    emit_dyn(d, 6, sym_off);  d += 16U;
    emit_dyn(d, 11, 24U);     d += 16U;
    emit_dyn(d, 4, hash_off); d += 16U;
    emit_dyn(d, 7, rela_off); d += 16U;
    emit_dyn(d, 8, 24U);      d += 16U;
    emit_dyn(d, 9, 24U);      d += 16U;
    emit_dyn(d, 0, 0U);       d += 16U;

    emit_ehdr(img, 3U);
    emit_phdr(img + 64U + 56U * 0U, 1U, 5U /* RX */, 0U, 0U, 4096U, 4096U);
    emit_phdr(img + 64U + 56U * 1U, 1U, 6U /* RW */, 4096U, 4096U, 4096U, 4096U);
    emit_phdr(img + 64U + 56U * 2U, 2U, 4U /* R  */, dyn_off, dyn_off, (uint64_t)(d - (img + dyn_off)), (uint64_t)(d - (img + dyn_off)));
    return 8192U;
}

/* --- Mock PAL + memory ops --- */
typedef struct mock_code {
    bool active, sealed;
    int64_t rid;
    uint8_t *buf;
    size_t sz;
} mock_code_t;

typedef struct mock_data {
    bool active, freed;
    uint8_t *buf;
    size_t pages;
} mock_data_t;

typedef struct mock_state {
    rbt_pal_tls_t tls;
    mock_code_t code[8];
    size_t code_n;
    mock_data_t data[8];
    size_t data_n;
    int seal_calls;
    int free_data_calls;
} mock_state_t;

static int *ms_errno(void *u) { return &((mock_state_t *)u)->tls.err; }
static void *ms_alloc_pages(void *u, uint64_t hint, size_t pages, uint32_t prot) {
    (void)hint;
    mock_state_t *s = (mock_state_t *)u;
    assert(prot == RBT_PROT_READWRITE);
    uint8_t *b = (uint8_t *)calloc(pages, 4096U);
    assert(b != NULL);
    s->data[s->data_n].active = true;
    s->data[s->data_n].freed = false;
    s->data[s->data_n].buf = b;
    s->data[s->data_n].pages = pages;
    s->data_n++;
    return b;
}
static int ms_free_pages(void *u, void *addr, size_t pages) {
    mock_state_t *s = (mock_state_t *)u;
    for (size_t i = 0; i < s->data_n; i++) {
        if (s->data[i].active && !s->data[i].freed && s->data[i].buf == addr && s->data[i].pages == pages) {
            free(s->data[i].buf);
            s->data[i].buf = NULL;
            s->data[i].freed = true;
            s->free_data_calls++;
            return 0;
        }
    }
    assert(0 && "free_pages called on sealed CodeRx or unknown VA");
    return -1;
}
static int64_t ms_alloc_dual(void *u, uint64_t hint, size_t pages, uint64_t *out_va) {
    (void)hint;
    mock_state_t *s = (mock_state_t *)u;
    uint8_t *b = (uint8_t *)calloc(pages, 4096U);
    assert(b != NULL);
    size_t idx = s->code_n++;
    s->code[idx].active = true;
    s->code[idx].sealed = false;
    s->code[idx].rid = (int64_t)(idx + 10U);
    s->code[idx].buf = b;
    s->code[idx].sz = pages * 4096U;
    *out_va = (uint64_t)(uintptr_t)b;
    return s->code[idx].rid;
}
static int ms_write_dual(void *u, int64_t rid, uint64_t off, const void *src, size_t len) {
    mock_state_t *s = (mock_state_t *)u;
    for (size_t i = 0; i < s->code_n; i++) {
        if (s->code[i].rid == rid) {
            assert(!s->code[i].sealed);
            assert(off + len <= s->code[i].sz);
            memcpy(s->code[i].buf + off, src, len);
            return 0;
        }
    }
    return -1;
}
static int ms_seal(void *u, int64_t rid) {
    mock_state_t *s = (mock_state_t *)u;
    for (size_t i = 0; i < s->code_n; i++) {
        if (s->code[i].rid == rid) {
            s->code[i].sealed = true;
            s->seal_calls++;
            return 0;
        }
    }
    return -1;
}
static void ms_cleanup(mock_state_t *s) {
    for (size_t i = 0; i < s->code_n; i++) {
        free(s->code[i].buf);
        s->code[i].buf = NULL;
    }
    for (size_t i = 0; i < s->data_n; i++) {
        if (!s->data[i].freed) {
            free(s->data[i].buf);
            s->data[i].buf = NULL;
        }
    }
}

static void setup_posix(rbt_posix_ctx_t *p) {
    rbt_posix_cfg_t cfg;
    memset(&cfg, 0, sizeof(cfg));
    assert(rbt_posix_init(p, &cfg) == 0);
    assert(rbt_vfs_mount_tmpfs(p, "/", 1024U * 1024U) == 0);
    assert(rbt_posix_mkdir(p, "/pkg", 0755U) == 0);
    assert(rbt_posix_mkdir(p, "/pkg/PIL", 0755U) == 0);
    assert(rbt_posix_mkdir(p, "/usr", 0755U) == 0);
    assert(rbt_posix_mkdir(p, "/usr/lib", 0755U) == 0);
}

static void write_file(rbt_posix_ctx_t *p, const char *path, const uint8_t *buf, size_t n) {
    int fd = rbt_posix_open(p, path, RBT_O_CREAT | RBT_O_WRONLY | RBT_O_TRUNC, 0644U);
    assert(fd >= 0);
    assert(rbt_posix_write(p, fd, buf, n) == (int64_t)n);
    assert(rbt_posix_close(p, fd) == 0);
}

static void test_unbound_fails_closed(void) {
    rbt_musl_dl_reset();
    assert(rbt_musl_dlerror() == NULL);
    assert(rbt_musl_dlopen("libfoo.so", 0) == NULL);
    assert(rbt_musl_dlerror() != NULL);
    assert(rbt_musl_dlerror() == NULL);
    assert(rbt_musl_dlsym(NULL, "host_helper") == NULL);
    assert(rbt_musl_dlerror() != NULL);
    assert(rbt_musl_dlclose(NULL) == -1);
    assert(rbt_musl_dlerror() != NULL);
}

static void test_host_syms_and_self_handle(void) {
    (void)host_helper_stub;
    rbt_posix_ctx_t p;
    mock_state_t ms;
    memset(&ms, 0, sizeof(ms));
    setup_posix(&p);

    rbt_pal_backend_t pal;
    memset(&pal, 0, sizeof(pal));
    pal.user = &ms;
    pal.get_errno = ms_errno;

    rbt_dl_pal_mem_ops_t mem = {
        .user = &ms,
        .alloc_pages = ms_alloc_pages,
        .free_pages = ms_free_pages,
        .alloc_dual_code = ms_alloc_dual,
        .write_dual_code = ms_write_dual,
        .seal_code_rx = ms_seal,
    };

    assert(rbt_musl_dl_bind(&p, &pal, &mem, NULL) == RBT_DL_OK);
    void *self = rbt_musl_dlopen(NULL, 0);
    assert(self != NULL);
    assert(rbt_musl_dlsym(self, "host_helper") == (void *)(uintptr_t)0xdeadbeef00001234ULL);
    assert(rbt_musl_dlsym(NULL, "host_fn") == (void *)(uintptr_t)0x0000000000401000ULL);
    assert(rbt_musl_dlsym(self, "no_such_sym") == NULL);
    assert(rbt_musl_dlerror() != NULL);
    assert(rbt_musl_dlclose(self) == 0);

    rbt_musl_dl_reset();
    ms_cleanup(&ms);
    rbt_posix_destroy(&p);
}

static void test_pkg_usrlib_and_wx_enforcement(void) {
    rbt_posix_ctx_t p;
    mock_state_t ms;
    memset(&ms, 0, sizeof(ms));
    setup_posix(&p);

    uint8_t good_so[8192];
    size_t good_sz = build_ext_so(good_so, sizeof(good_so), false);
    uint8_t bad_so[8192];
    size_t bad_sz = build_ext_so(bad_so, sizeof(bad_so), true);

    write_file(&p, "/pkg/PIL/_imaging.so", good_so, good_sz);
    write_file(&p, "/usr/lib/libfallback.so", good_so, good_sz);
    write_file(&p, "/pkg/bad_rwx.so", bad_so, bad_sz);

    rbt_pal_backend_t pal;
    memset(&pal, 0, sizeof(pal));
    pal.user = &ms;
    pal.get_errno = ms_errno;

    rbt_dl_pal_mem_ops_t mem = {
        .user = &ms,
        .alloc_pages = ms_alloc_pages,
        .free_pages = ms_free_pages,
        .alloc_dual_code = ms_alloc_dual,
        .write_dual_code = ms_write_dual,
        .seal_code_rx = ms_seal,
    };

    assert(rbt_musl_dl_bind(&p, &pal, &mem, NULL) == RBT_DL_OK);

    /* Reject path traversal. */
    assert(rbt_musl_dlopen("../evil.so", 0) == NULL);
    assert(rbt_musl_dlerror() != NULL);

    /* Reject strict-W^X violating RWX PT_LOAD. */
    assert(rbt_musl_dlopen("/pkg/bad_rwx.so", 0) == NULL);
    assert(rbt_musl_dlerror() != NULL);

    /* Load via explicit /pkg path. */
    void *h1 = rbt_musl_dlopen("/pkg/PIL/_imaging.so", 0);
    assert(h1 != NULL);
    assert(rbt_musl_dlerror() == NULL);
    assert(ms.seal_calls == 1);
    assert(ms.code[0].sealed);

    void *slot = rbt_musl_dlsym(h1, "ext_host_slot");
    assert(slot != NULL);
    assert(get64((const uint8_t *)slot) == 0xdeadbeef00001234ULL);
    void *ext_init_addr = rbt_musl_dlsym(h1, "ext_init");
    assert(ext_init_addr != NULL);

    /* dladdr hit on loaded .so symbol and miss on NULL / unmapped addresses. */
    rbt_dl_info_t info;
    memset(&info, 0, sizeof(info));
    assert(rbt_musl_dladdr(ext_init_addr, &info) == 1);
    assert(info.dli_fname != NULL && strcmp(info.dli_fname, "pkg/PIL/_imaging.so") == 0);
    assert(info.dli_fbase != NULL);
    assert(rbt_musl_dladdr(slot, &info) == 1);
    assert(info.dli_fname != NULL && strcmp(info.dli_fname, "pkg/PIL/_imaging.so") == 0);
    assert(rbt_musl_dladdr(NULL, &info) == 0);
    assert(rbt_musl_dladdr((const void *)(uintptr_t)0xdead0000ULL, &info) == 0);
    assert(rbt_musl_dladdr(ext_init_addr, NULL) == 0);

    /* Refcount hit on duplicate open via relative /pkg lookup. */
    void *h1b = rbt_musl_dlopen("PIL/_imaging.so", 0);
    assert(h1b == h1);
    assert(ms.seal_calls == 1);

    /* Load via /usr/lib fallback. */
    void *h2 = rbt_musl_dlopen("libfallback.so", 0);
    assert(h2 != NULL && h2 != h1);
    assert(ms.seal_calls == 2);

    assert(rbt_musl_dlclose(h1b) == 0);
    assert(ms.free_data_calls == 0); /* still refcount 1 */
    assert(rbt_musl_dlclose(h1) == 0);
    assert(ms.free_data_calls == 1); /* RW freed, CodeRx never freed */
    assert(rbt_musl_dlclose(h2) == 0);
    assert(ms.free_data_calls == 2);

    rbt_musl_dl_reset();
    ms_cleanup(&ms);
    rbt_posix_destroy(&p);
}

static void test_builtin_sonames(void) {
    assert(rbt_musl_is_builtin_soname("libc.musl-x86_64.so.1"));
    assert(rbt_musl_is_builtin_soname("libc.so.6"));
    assert(rbt_musl_is_builtin_soname("libm.so.6"));
    assert(rbt_musl_is_builtin_soname("libpthread.so.0"));
    assert(rbt_musl_is_builtin_soname("libdl.so.2"));
    assert(rbt_musl_is_builtin_soname("librt.so.1"));
    assert(rbt_musl_is_builtin_soname("libstdc++.so.6"));
    assert(rbt_musl_is_builtin_soname("libgcc_s.so.1"));
    assert(!rbt_musl_is_builtin_soname("libcustom.so"));
    assert(!rbt_musl_is_builtin_soname(""));
    assert(!rbt_musl_is_builtin_soname(NULL));

    rbt_posix_ctx_t p;
    mock_state_t ms;
    memset(&ms, 0, sizeof(ms));
    setup_posix(&p);
    rbt_pal_backend_t pal;
    memset(&pal, 0, sizeof(pal));
    pal.user = &ms;
    pal.get_errno = ms_errno;
    rbt_dl_pal_mem_ops_t mem = {
        .user = &ms,
        .alloc_pages = ms_alloc_pages,
        .free_pages = ms_free_pages,
        .alloc_dual_code = ms_alloc_dual,
        .write_dual_code = ms_write_dual,
        .seal_code_rx = ms_seal,
    };
    assert(rbt_musl_dl_bind(&p, &pal, &mem, NULL) == RBT_DL_OK);

    void *h = rbt_musl_dlopen("libc.musl-x86_64.so.1", 0);
    assert(h != NULL);
    assert(rbt_musl_dlsym(h, "malloc") == (void *)(uintptr_t)0x0000000000402000ULL);
    assert(rbt_musl_dlclose(h) == 0);

    rbt_musl_dl_reset();
    ms_cleanup(&ms);
    rbt_posix_destroy(&p);
}

static size_t build_four_seg_tls_so(uint8_t *img, size_t cap) {
    assert(cap >= 4U * 4096U);
    memset(img, 0, 4U * 4096U);

    const uint64_t ro1_va = 0x0000U, rx_va = 0x1000U, ro2_va = 0x2000U, rw_va = 0x3000U;
    const uint64_t str_va = 0x0400U, sym_va = 0x0500U, hash_va = 0x0700U, rela_va = 0x0800U;
    const uint64_t tdata_va = 0x3400U, slot_va = 0x3300U;

    const char *s_need = "libc.musl-x86_64.so.1";
    const char *s_exp  = "tls_mod_fn";
    const char *s_imp  = "malloc";
    uint32_t sp = 1U;
    uint32_t o_need = sp; memcpy(img + str_va + sp, s_need, strlen(s_need) + 1U); sp += (uint32_t)strlen(s_need) + 1U;
    uint32_t o_exp  = sp; memcpy(img + str_va + sp, s_exp,  strlen(s_exp)  + 1U); sp += (uint32_t)strlen(s_exp)  + 1U;
    uint32_t o_imp  = sp; memcpy(img + str_va + sp, s_imp,  strlen(s_imp)  + 1U); sp += (uint32_t)strlen(s_imp)  + 1U;

    emit_sym(img + sym_va + 24U * 1U, o_exp, 1U, 2U, 1U, rx_va + 0x10U, 4U);
    emit_sym(img + sym_va + 24U * 2U, o_imp, 1U, 2U, 0U, 0U, 0U);
    put32(img + hash_va + 0U, 1U);
    put32(img + hash_va + 4U, 3U);
    put32(img + hash_va + 8U, 1U);

    emit_rela(img + rela_va + 0U,  slot_va,      0U, 16U /* DTPMOD64 */, 0);
    emit_rela(img + rela_va + 24U, slot_va + 8U, 2U, 6U  /* GLOB_DAT */, 0);

    img[rx_va + 0x10U] = 0xc3U;
    put32(img + ro2_va, 0x12345678U);
    put32(img + tdata_va, 0xCAFEBABEU);

    uint8_t *d = img + rw_va;
    emit_dyn(d, 1,  o_need);  d += 16U;
    emit_dyn(d, 5,  str_va);  d += 16U;
    emit_dyn(d, 10, sp);      d += 16U;
    emit_dyn(d, 6,  sym_va);  d += 16U;
    emit_dyn(d, 11, 24U);     d += 16U;
    emit_dyn(d, 4,  hash_va); d += 16U;
    emit_dyn(d, 7,  rela_va); d += 16U;
    emit_dyn(d, 8,  48U);     d += 16U;
    emit_dyn(d, 9,  24U);     d += 16U;
    emit_dyn(d, 0,  0U);      d += 16U;

    emit_ehdr(img, 7U);
    emit_phdr(img + 64U + 56U * 0U, 6U /* PT_PHDR */, 4U, 64U, 64U, 7U * 56U, 7U * 56U);
    emit_phdr(img + 64U + 56U * 1U, 1U, 4U /* R   */, ro1_va, ro1_va, 0x0f00U, 0x0f00U);
    emit_phdr(img + 64U + 56U * 2U, 1U, 5U /* R E */, rx_va,  rx_va,  0x0100U, 0x0100U);
    emit_phdr(img + 64U + 56U * 3U, 1U, 4U /* R   */, ro2_va, ro2_va, 0x0100U, 0x0100U);
    emit_phdr(img + 64U + 56U * 4U, 1U, 6U /* RW  */, rw_va,  rw_va,  0x0500U, 0x0800U);
    emit_phdr(img + 64U + 56U * 5U, 7U /* PT_TLS */,  4U, tdata_va, tdata_va, 4U, 16U);
    emit_phdr(img + 64U + 56U * 6U, 2U, 6U,           rw_va, rw_va, (uint64_t)(d - (img + rw_va)), (uint64_t)(d - (img + rw_va)));
    return 4U * 4096U;
}

typedef struct phdr_seen {
    int count;
    uint64_t modid;
    char name[128];
} phdr_seen_t;

static int phdr_cb(const rbt_dl_phdr_info_t *info, size_t size, void *data) {
    assert(size == sizeof(rbt_dl_phdr_info_t));
    phdr_seen_t *s = (phdr_seen_t *)data;
    s->count++;
    s->modid = info->dlpi_tls_modid;
    snprintf(s->name, sizeof(s->name), "%s", info->dlpi_name);
    return 0;
}

static void test_four_seg_slot_tls_and_phdr(void) {
    uint8_t img[4U * 4096U];
    size_t sz = build_four_seg_tls_so(img, sizeof(img));

    /* Verify contiguous 16 MiB slot plan (15 MiB RO+RX, 1 MiB RW). */
    rbt_so_slot_plan_t plan;
    assert(rbt_musl_compute_so_slot_plan(img, sz, 0U, &plan) == RBT_DL_OK);
    uint64_t boundary = RBT_SO_ARENA_BASE + RBT_SO_SLOT_RX_BYTES;
    assert(plan.load_bias == boundary - 0x3000ULL);
    assert(plan.dual_count == 3U);
    assert(plan.rw_count == 1U);
    assert(plan.dual_hints[0] == plan.load_bias + 0x0000ULL);
    assert(plan.dual_hints[1] == plan.load_bias + 0x1000ULL);
    assert(plan.dual_hints[2] == plan.load_bias + 0x2000ULL);
    assert(plan.rw_hints[0] == boundary);

    /* Load through rbt_musl_dlopen and exercise per-thread __tls_get_addr + dl_iterate_phdr. */
    rbt_posix_ctx_t p;
    mock_state_t ms;
    memset(&ms, 0, sizeof(ms));
    setup_posix(&p);
    write_file(&p, "/pkg/libtls4.so", img, sz);

    rbt_pal_backend_t pal;
    memset(&pal, 0, sizeof(pal));
    pal.user = &ms;
    pal.get_errno = ms_errno;
    rbt_dl_pal_mem_ops_t mem = {
        .user = &ms,
        .alloc_pages = ms_alloc_pages,
        .free_pages = ms_free_pages,
        .alloc_dual_code = ms_alloc_dual,
        .write_dual_code = ms_write_dual,
        .seal_code_rx = ms_seal,
    };
    assert(rbt_musl_dl_bind(&p, &pal, &mem, NULL) == RBT_DL_OK);

    void *h = rbt_musl_dlopen("/pkg/libtls4.so", 0);
    assert(h != NULL);
    assert(ms.seal_calls == 3);

    phdr_seen_t seen;
    memset(&seen, 0, sizeof(seen));
    assert(rbt_musl_dl_iterate_phdr(phdr_cb, &seen) == 0);
    assert(seen.count == 1);
    assert(strcmp(seen.name, "pkg/libtls4.so") == 0);
    assert(seen.modid == 2ULL);

    rbt_tls_index_t ti0 = { .ti_module = seen.modid, .ti_offset = 0U };
    rbt_tls_index_t ti4 = { .ti_module = seen.modid, .ti_offset = 4U };

    rbt_musl_tls_set_thread_id(1ULL);
    uint8_t *t1 = (uint8_t *)rbt_musl_tls_get_addr(&ti0);
    assert(t1 != NULL);
    assert(((uint32_t)t1[0] | ((uint32_t)t1[1] << 8U) | ((uint32_t)t1[2] << 16U) | ((uint32_t)t1[3] << 24U)) == 0xCAFEBABEU);
    for (size_t i = 4U; i < 16U; i++) {
        assert(t1[i] == 0U);
    }
    uint8_t *t1_off4 = (uint8_t *)rbt_musl_tls_get_addr(&ti4);
    assert(t1_off4 == t1 + 4);
    t1[0] = 0x55U;

    /* Thread 2 must receive an independent fresh TLS copy. */
    rbt_musl_tls_set_thread_id(2ULL);
    uint8_t *t2 = (uint8_t *)rbt_musl_tls_get_addr(&ti0);
    assert(t2 != NULL && t2 != t1);
    assert(((uint32_t)t2[0] | ((uint32_t)t2[1] << 8U) | ((uint32_t)t2[2] << 16U) | ((uint32_t)t2[3] << 24U)) == 0xCAFEBABEU);

    /* Thread 1 retains its mutation. */
    rbt_musl_tls_set_thread_id(1ULL);
    assert(((uint8_t *)rbt_musl_tls_get_addr(&ti0))[0] == 0x55U);

    assert(rbt_musl_dlclose(h) == 0);
    rbt_musl_dl_reset();
    ms_cleanup(&ms);
    rbt_posix_destroy(&p);
}

static void test_real_nuget_slot_plans(void) {
    const char *home = getenv("HOME");
    if (home == NULL || home[0] == '\0') {
        return;
    }
    const char *rels[] = {
        ".nuget/packages/microsoft.netcore.app.runtime.linux-musl-x64/10.0.16/runtimes/linux-musl-x64/native/libSystem.Native.so",
        ".nuget/packages/harfbuzzsharp.nativeassets.linux/8.3.1.1/runtimes/linux-musl-x64/native/libHarfBuzzSharp.so",
        ".nuget/packages/skiasharp.nativeassets.linux.nodependencies/2.88.9/runtimes/linux-musl-x64/native/libSkiaSharp.so",
        ".nuget/packages/microsoft.netcore.app.runtime.linux-musl-x64/10.0.16/runtimes/linux-musl-x64/native/libclrjit.so",
        ".nuget/packages/microsoft.netcore.app.runtime.linux-musl-x64/10.0.16/runtimes/linux-musl-x64/native/libcoreclr.so",
    };
    for (size_t i = 0U; i < sizeof(rels) / sizeof(rels[0]); i++) {
        char path[512];
        snprintf(path, sizeof(path), "%s/%s", home, rels[i]);
        FILE *f = fopen(path, "rb");
        if (f == NULL) {
            continue;
        }
        fseek(f, 0, SEEK_END);
        long sz = ftell(f);
        fseek(f, 0, SEEK_SET);
        uint8_t *buf = (uint8_t *)malloc((size_t)sz);
        assert(buf != NULL);
        assert(fread(buf, 1U, (size_t)sz, f) == (size_t)sz);
        fclose(f);

        rbt_so_slot_plan_t plan;
        int rc = rbt_musl_compute_so_slot_plan(buf, (size_t)sz, (uint32_t)i, &plan);
        assert(rc == RBT_DL_OK);
        uint64_t slot_base = RBT_SO_ARENA_BASE + (uint64_t)i * RBT_SO_SLOT_STRIDE;
        uint64_t boundary = slot_base + RBT_SO_SLOT_RX_BYTES;
        assert(plan.load_bias == boundary - plan.rw_min);
        assert(plan.dual_count >= 2U && plan.rw_count >= 1U);
        for (uint32_t d = 0U; d < plan.dual_count; d++) {
            assert(plan.dual_hints[d] >= slot_base && plan.dual_hints[d] < boundary);
        }
        for (uint32_t w = 0U; w < plan.rw_count; w++) {
            assert(plan.rw_hints[w] >= boundary && plan.rw_hints[w] < slot_base + RBT_SO_SLOT_STRIDE);
        }
        free(buf);
    }
}

int main(void) {
    RUN_TEST(test_unbound_fails_closed);
    RUN_TEST(test_host_syms_and_self_handle);
    RUN_TEST(test_pkg_usrlib_and_wx_enforcement);
    RUN_TEST(test_builtin_sonames);
    RUN_TEST(test_four_seg_slot_tls_and_phdr);
    RUN_TEST(test_real_nuget_slot_plans);
    printf("ALL %d rbt_musl_dl tests passed.\n", g_passed);
    return 0;
}
