/* Host unit test runner for the rbt-os capability-scoped JVM.
 *
 * Exercises:
 *   - Objects, inheritance, constructors, field get/put, virtual dispatch, statics
 *   - Arrays (int[], byte[] sign extension), arraylength, bounds/null/negative-size checks
 *   - Recursion (fib, fact), loops (iinc/goto), branches, div/rem including INT_MIN/-1
 *   - Exceptions (athrow, try/catch, cross-frame unwinding, catch-all, uncaught)
 *   - Capability grants (rbt/cap/Clock, Random, Pkg) & revocations
 *   - Ambient authority denials (java/io/File.<init>, java/lang/Runtime.exec, java/net/Socket)
 *   - Step budget & GC slot reclamation + coalescing free-list arena stress test
 *   - Wave 2: anewarray/aastore/aaload, checkcast/instanceof, tableswitch/lookupswitch,
 *     swap/dup2, and malformed switch/anewarray negative tests
 *   - Wave 3: interfaces (interfaces[], InterfaceMethodref, invokeinterface, default methods,
 *     AbstractMethodError/IncompatibleClassChangeError/NullPointerException, interface
 *     checkcast/instanceof/covariant arrays), i2l/l2i/bitwise/shifts, ldc class literals,
 *     String length/charAt/equals, and malformed interfaces[]/InterfaceMethodref tests
 *   - Wave 4: lmul/ldiv/lrem/lneg/lshl/lshr/lushr, i2b/i2c/i2s, if_acmpeq/if_acmpne,
 *     wide prefix (+ OOB/unsupported negative tests), String.substring (+ SIOOBE),
 *     StringBuilder (+ chaining, growth, overflow OOM, GC root stress), and
 *     capability-scoped Packages/1 class loader (jvm_load_class_from_cap)
 *   - Malformed .class parser rejection (23 negative fixtures + oversized class)
 */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "jvm.h"
#include "jvm_fixtures.h"

static int g_pass = 0;
static int g_fail = 0;

#define CHECK(cond, msg) do {                                   \
    if (cond) {                                                 \
        g_pass++;                                               \
    } else {                                                    \
        g_fail++;                                               \
        fprintf(stderr, "FAIL [%s:%d]: %s\n",                   \
                __FILE__, __LINE__, (msg));                     \
    }                                                           \
} while (0)

typedef struct mock_cap_ctx {
    uint64_t clock_ns;
    uint8_t next_rand;
    uint64_t expected_pkg_cap;
    uint64_t last_hash_hi;
    uint64_t last_hash_lo;
    uint32_t clock_calls;
    uint32_t random_calls;
    uint32_t pkg_calls;
} mock_cap_ctx_t;

static int mock_clock(void *ctx, uint64_t *out_ns) {
    mock_cap_ctx_t *m = (mock_cap_ctx_t *)ctx;
    m->clock_calls++;
    m->clock_ns += 1000ULL;
    *out_ns = m->clock_ns;
    return 0;
}

static int mock_random(void *ctx, uint8_t *buf, size_t len) {
    mock_cap_ctx_t *m = (mock_cap_ctx_t *)ctx;
    m->random_calls++;
    for (size_t i = 0; i < len; i++) {
        buf[i] = (uint8_t)(m->next_rand + i);
    }
    return 0;
}

static int64_t mock_pkg_open(
    void *ctx,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    uint64_t *out_size)
{
    mock_cap_ctx_t *m = (mock_cap_ctx_t *)ctx;
    m->pkg_calls++;
    m->last_hash_hi = hash_hi;
    m->last_hash_lo = hash_lo;
    if (pkg_cap != m->expected_pkg_cap) {
        return -1;
    }
    if (hash_hi == 0xF694CE8DD5ED3057ULL && hash_lo == 0x69B458AD8C5C2657ULL) {
        *out_size = 15ULL;
        return 77;
    }
    return -1;
}

enum {
    MOCK_ASSET_OK = 0,
    MOCK_ASSET_OPEN_ERR,
    MOCK_ASSET_ZERO_SIZE,
    MOCK_ASSET_OVERSIZE,
    MOCK_ASSET_EARLY_EOF,
    MOCK_ASSET_OVERREAD,
    MOCK_ASSET_GROWN_EOF,
    MOCK_ASSET_READ_ERR,
    MOCK_ASSET_CLOSE_ERR,
    MOCK_ASSET_ZERO_HANDLE
};

typedef struct mock_asset_ctx {
    int mode;
    int mock_errno;
    int open_errno;
    int read_errno;
    int close_errno;
    uint64_t expect_cap;
    const uint8_t *data;
    size_t data_len;
    uint64_t declared_size;
    size_t max_read;
    int open_calls;
    int read_calls;
    int close_calls;
    int handle_open;
    int64_t next_handle;
} mock_asset_ctx_t;

static int mock_asset_get_err(void *c) {
    return ((mock_asset_ctx_t *)c)->mock_errno;
}

static int64_t mock_asset_open(
    void *c,
    uint64_t cap,
    uint64_t hi,
    uint64_t lo,
    uint64_t *out_sz)
{
    (void)hi;
    (void)lo;
    mock_asset_ctx_t *m = (mock_asset_ctx_t *)c;
    m->open_calls++;
    if (m->mode == MOCK_ASSET_ZERO_HANDLE) {
        m->mock_errno = 0;
        return 0;
    }
    if (m->mode == MOCK_ASSET_OPEN_ERR || cap != m->expect_cap) {
        m->mock_errno = m->open_errno;
        return -1;
    }
    m->handle_open = 1;
    if (m->mode == MOCK_ASSET_ZERO_SIZE) {
        *out_sz = 0ULL;
    } else if (m->mode == MOCK_ASSET_OVERSIZE) {
        *out_sz = 99999ULL;
    } else {
        *out_sz = m->declared_size;
    }
    return m->next_handle++;
}

static int64_t mock_asset_read(
    void *c,
    int64_t h,
    uint64_t off,
    void *dst,
    size_t len)
{
    mock_asset_ctx_t *m = (mock_asset_ctx_t *)c;
    m->read_calls++;
    if (!m->handle_open || h <= 0) {
        m->mock_errno = 22;
        return -1;
    }
    if (m->mode == MOCK_ASSET_READ_ERR && m->read_calls == 2) {
        m->mock_errno = m->read_errno;
        return -1;
    }
    if (m->mode == MOCK_ASSET_OVERREAD) {
        return (int64_t)(len + 1U);
    }
    if (off >= (uint64_t)m->data_len) {
        if (m->mode == MOCK_ASSET_GROWN_EOF) {
            ((uint8_t *)dst)[0] = 0xAAU;
            return 1;
        }
        return 0;
    }
    if (m->mode == MOCK_ASSET_EARLY_EOF && m->read_calls == 2) {
        return 0;
    }
    size_t avail = m->data_len - (size_t)off;
    size_t n = (len < avail) ? len : avail;
    if (m->max_read > 0U && n > m->max_read) {
        n = m->max_read;
    }
    memcpy(dst, m->data + off, n);
    return (int64_t)n;
}

static int mock_asset_close(void *c, int64_t h) {
    mock_asset_ctx_t *m = (mock_asset_ctx_t *)c;
    m->close_calls++;
    if (!m->handle_open || h <= 0) {
        m->mock_errno = 22;
        return -1;
    }
    m->handle_open = 0;
    if (m->mode == MOCK_ASSET_CLOSE_ERR) {
        m->mock_errno = m->close_errno;
        return -1;
    }
    return 0;
}

typedef struct mock_pkg_entry {
    uint64_t hash_hi;
    uint64_t hash_lo;
    const uint8_t *bytes;
    size_t len;
} mock_pkg_entry_t;

typedef struct mock_pkg_store {
    uint64_t valid_cap;
    const mock_pkg_entry_t *entries;
    size_t count;
    uint32_t calls;
    uint64_t last_cap;
    uint64_t last_hi;
    uint64_t last_lo;
} mock_pkg_store_t;

static int mock_pkg_read_class(
    void *ctx,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    const uint8_t **out_bytes,
    size_t *out_len)
{
    mock_pkg_store_t *s = (mock_pkg_store_t *)ctx;
    if (s == NULL) {
        return JVM_ERR_ACCESS_DENIED;
    }
    s->calls++;
    s->last_cap = pkg_cap;
    s->last_hi = hash_hi;
    s->last_lo = hash_lo;
    if (pkg_cap == 0ULL || pkg_cap != s->valid_cap) {
        return JVM_ERR_ACCESS_DENIED;
    }
    for (size_t i = 0; i < s->count; i++) {
        if (s->entries[i].hash_hi == hash_hi && s->entries[i].hash_lo == hash_lo) {
            *out_bytes = s->entries[i].bytes;
            *out_len = s->entries[i].len;
            return 0;
        }
    }
    return JVM_ERR_NOT_FOUND;
}

static int load_class(jvm_vm_t *vm, jvm_class_t *slot, const uint8_t *data, size_t len) {
    jvm_status_t rc = jvm_class_parse(&vm->arena, data, len, slot);
    if (rc != JVM_OK) {
        fprintf(stderr, "parse failed: %d\n", (int)rc);
        return -1;
    }
    rc = jvm_vm_add_class(vm, slot);
    if (rc != JVM_OK) {
        fprintf(stderr, "add_class failed: %d\n", (int)rc);
        return -1;
    }
    return 0;
}

static void test_malformed_classes(void) {
    uint8_t arena_buf[65536];
    jvm_arena_t arena;
    jvm_class_t cls;

    struct {
        const char *name;
        const uint8_t *data;
        size_t len;
    } cases[] = {
        { "BadMagic",     g_bad_BadMagic,     sizeof(g_bad_BadMagic) },
        { "BadVersion",   g_bad_BadVersion,   sizeof(g_bad_BadVersion) },
        { "TruncHeader",  g_bad_TruncHeader,  sizeof(g_bad_TruncHeader) },
        { "BadCpTag",     g_bad_BadCpTag,     sizeof(g_bad_BadCpTag) },
        { "TruncUtf8",    g_bad_TruncUtf8,    sizeof(g_bad_TruncUtf8) },
        { "LongOverflow", g_bad_LongOverflow, sizeof(g_bad_LongOverflow) },
        { "LongSlotRef",  g_bad_LongSlotRef,  sizeof(g_bad_LongSlotRef) },
        { "BadCpIndex",   g_bad_BadCpIndex,   sizeof(g_bad_BadCpIndex) },
        { "TrailingByte", g_bad_TrailingByte, sizeof(g_bad_TrailingByte) },
        { "BadExcRange",      g_bad_BadExcRange,      sizeof(g_bad_BadExcRange) },
        { "BadMaxStack",      g_bad_BadMaxStack,      sizeof(g_bad_BadMaxStack) },
        { "BadIfaceIndex",    g_bad_BadIfaceIndex,    sizeof(g_bad_BadIfaceIndex) },
        { "BadIfaceOob",      g_bad_BadIfaceOob,      sizeof(g_bad_BadIfaceOob) },
        { "BadIfaceSelf",     g_bad_BadIfaceSelf,     sizeof(g_bad_BadIfaceSelf) },
        { "BadIfaceDup",      g_bad_BadIfaceDup,      sizeof(g_bad_BadIfaceDup) },
        { "BadIfaceArray",    g_bad_BadIfaceArray,    sizeof(g_bad_BadIfaceArray) },
        { "BadIfaceTrunc",    g_bad_BadIfaceTrunc,    sizeof(g_bad_BadIfaceTrunc) },
        { "BadIfaceFlags",    g_bad_BadIfaceFlags,    sizeof(g_bad_BadIfaceFlags) },
        { "BadIfaceRefClass", g_bad_BadIfaceRefClass, sizeof(g_bad_BadIfaceRefClass) },
        { "BadIfaceRefNat",   g_bad_BadIfaceRefNat,   sizeof(g_bad_BadIfaceRefNat) },
        { "BadIfaceRefDesc",  g_bad_BadIfaceRefDesc,  sizeof(g_bad_BadIfaceRefDesc) },
        { "BadIfaceRefInit",  g_bad_BadIfaceRefInit,  sizeof(g_bad_BadIfaceRefInit) },
        { "BadIfaceRefArray", g_bad_BadIfaceRefArray, sizeof(g_bad_BadIfaceRefArray) },
    };

    for (size_t i = 0; i < sizeof(cases) / sizeof(cases[0]); i++) {
        jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
        jvm_status_t rc = jvm_class_parse(&arena, cases[i].data, cases[i].len, &cls);
        char msg[128];
        snprintf(msg, sizeof(msg), "malformed class %s must be rejected", cases[i].name);
        CHECK(rc != JVM_OK, msg);
    }

    /* Oversized class length check. */
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_class_Base, JVM_MAX_CLASS_SIZE + 1U, &cls) == JVM_ERR_LIMIT,
          "oversized class rejected");
    /* Exact magic check. */
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_BadMagic, sizeof(g_bad_BadMagic), &cls) == JVM_ERR_MAGIC,
          "bad magic yields JVM_ERR_MAGIC");
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_BadVersion, sizeof(g_bad_BadVersion), &cls) == JVM_ERR_VERSION,
          "bad version yields JVM_ERR_VERSION");
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_TruncHeader, sizeof(g_bad_TruncHeader), &cls) == JVM_ERR_TRUNCATED,
          "truncated header yields JVM_ERR_TRUNCATED");
    /* Specific status checks for malformed interfaces[] / InterfaceMethodref. */
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_BadIfaceIndex, sizeof(g_bad_BadIfaceIndex), &cls) == JVM_ERR_BAD_CP_INDEX,
          "bad interface CP tag yields JVM_ERR_BAD_CP_INDEX");
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_BadIfaceOob, sizeof(g_bad_BadIfaceOob), &cls) == JVM_ERR_BAD_CP_INDEX,
          "out-of-bounds interface index yields JVM_ERR_BAD_CP_INDEX");
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_BadIfaceTrunc, sizeof(g_bad_BadIfaceTrunc), &cls) == JVM_ERR_TRUNCATED,
          "truncated interfaces[] yields JVM_ERR_TRUNCATED");
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_BadIfaceSelf, sizeof(g_bad_BadIfaceSelf), &cls) == JVM_ERR_BAD_CLASS,
          "self-implementing interface yields JVM_ERR_BAD_CLASS");
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_BadIfaceDup, sizeof(g_bad_BadIfaceDup), &cls) == JVM_ERR_BAD_CLASS,
          "duplicate interface entry yields JVM_ERR_BAD_CLASS");
    jvm_arena_init(&arena, arena_buf, sizeof(arena_buf));
    CHECK(jvm_class_parse(&arena, g_bad_BadIfaceRefDesc, sizeof(g_bad_BadIfaceRefDesc), &cls) == JVM_ERR_BAD_DESC,
          "bad InterfaceMethodref descriptor yields JVM_ERR_BAD_DESC");
    /* Descriptor validation. */
    CHECK(jvm_parse_method_desc((const uint8_t *)"(II)I", 5U, NULL, NULL, NULL) == JVM_OK,
          "valid method descriptor accepted");
    CHECK(jvm_parse_method_desc((const uint8_t *)"(JJ)J", 5U, NULL, NULL, NULL) == JVM_OK,
          "valid long method descriptor accepted");
    CHECK(jvm_parse_method_desc((const uint8_t *)"(I", 2U, NULL, NULL, NULL) != JVM_OK,
          "malformed method descriptor rejected");
}

/* Wave 32 mock Packages/1 + VfsScope provider for host verification. */
typedef struct mock_vfs_node {
    int used;
    int is_dir;
    char path[JVM_VFS_MAX_PATH_LEN + 1U];
    uint8_t data[4096];
    size_t size;
} mock_vfs_node_t;

typedef struct mock_vfs_fd {
    int used;
    int64_t id;
    uint64_t cap;
    uint32_t rights;
    int node_idx;
} mock_vfs_fd_t;

typedef struct mock_w32_ctx {
    int last_err;
    int revoked;
    uint64_t expected_pkg_cap;
    uint64_t expected_log_cap;
    uint64_t expected_vfs_cap;
    size_t byte_quota;
    size_t bytes_used;
    int64_t next_fd;
    int pkg_opens;
    int pkg_closes;
    int vfs_opens;
    int vfs_closes;
    int vfs_unlinks;
    int vfs_revokes;
    char log_buf[512];
    size_t log_len;
    int bad_read_overflow;
    int bad_write_overflow;
    int bad_list_name_mode;
    mock_vfs_node_t nodes[32];
    mock_vfs_fd_t fds[16];
    int pkg_fd_open[2];
} mock_w32_ctx_t;

static mock_w32_ctx_t g_w32;

static int w32_node_find(mock_w32_ctx_t *m, const char *p, size_t plen) {
    for (int i = 0; i < 32; i++) {
        if (m->nodes[i].used && strlen(m->nodes[i].path) == plen &&
            (plen == 0U || memcmp(m->nodes[i].path, p, plen) == 0)) {
            return i;
        }
    }
    return -1;
}

static int w32_check_cap(mock_w32_ctx_t *m, uint64_t cap) {
    if (cap != m->expected_vfs_cap || cap == 0ULL) {
        m->last_err = JVM_PAL_EPERM;
        return 0;
    }
    if (m->revoked) {
        m->last_err = JVM_PAL_EREVOKED;
        return 0;
    }
    return 1;
}

static int w32_check_path(mock_w32_ctx_t *m, const char *p, size_t plen, int allow_empty) {
    if (plen == 0U) {
        if (allow_empty) return 1;
        m->last_err = JVM_PAL_EINVAL;
        return 0;
    }
    if (p == NULL || plen > JVM_VFS_MAX_PATH_LEN) {
        m->last_err = JVM_PAL_EINVAL;
        return 0;
    }
    if (p[0] == '/') {
        m->last_err = JVM_PAL_EPERM;
        return 0;
    }
    for (size_t i = 0; i < plen; i++) {
        if (p[i] == '.' && i + 1U < plen && p[i + 1U] == '.' &&
            (i == 0U || p[i - 1U] == '/') &&
            (i + 2U == plen || p[i + 2U] == '/')) {
            m->last_err = JVM_PAL_EPERM;
            return 0;
        }
    }
    return 1;
}

static int w32_vfs_last_err(void *ctx) {
    return ((mock_w32_ctx_t *)ctx)->last_err;
}

static int64_t w32_pkg_open(void *ctx, uint64_t cap, uint64_t hi, uint64_t lo, uint64_t *out_sz) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (cap != m->expected_pkg_cap || cap == 0ULL) {
        m->last_err = JVM_PAL_EPERM;
        return -1;
    }
    if (hi == 0xF694CE8DD5ED3057ULL && lo == 0x69B458AD8C5C2657ULL) {
        m->pkg_fd_open[0] = 1;
        m->pkg_opens++;
        if (out_sz) *out_sz = 15ULL;
        return 1;
    }
    if (hi == 0xFB7E1B4715060B78ULL && lo == 0xBAF03003C07846C4ULL) {
        m->pkg_fd_open[1] = 1;
        m->pkg_opens++;
        if (out_sz) *out_sz = 17ULL;
        return 2;
    }
    m->last_err = JVM_PAL_ENOENT;
    return -1;
}

static int64_t w32_pkg_read(void *ctx, int64_t h, uint64_t off, void *dst, size_t len) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    const char *src = NULL;
    size_t total = 0U;
    if (h == 1 && m->pkg_fd_open[0]) {
        src = "from-packages-1";
        total = 15U;
    } else if (h == 2 && m->pkg_fd_open[1]) {
        src = "rbt-pal-w2-config";
        total = 17U;
    } else {
        m->last_err = JVM_PAL_ENOENT;
        return -1;
    }
    if (off > total) {
        m->last_err = JVM_PAL_EINVAL;
        return -1;
    }
    size_t avail = total - (size_t)off;
    size_t to_read = (len < avail) ? len : avail;
    if (to_read > 0U) {
        memcpy(dst, src + off, to_read);
    }
    if (m->bad_read_overflow) {
        return (int64_t)len + 1;
    }
    return (int64_t)to_read;
}

static int w32_pkg_close(void *ctx, int64_t h) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if ((h == 1 && m->pkg_fd_open[0]) || (h == 2 && m->pkg_fd_open[1])) {
        m->pkg_fd_open[h - 1] = 0;
        m->pkg_closes++;
        return 0;
    }
    m->last_err = JVM_PAL_ENOENT;
    return -1;
}

static mock_vfs_fd_t *w32_find_fd(mock_w32_ctx_t *m, uint64_t cap, int64_t fd) {
    for (int i = 0; i < 16; i++) {
        if (m->fds[i].used && m->fds[i].id == fd && m->fds[i].cap == cap) {
            return &m->fds[i];
        }
    }
    return NULL;
}

static int64_t w32_vfs_open(void *ctx, uint64_t cap, const char *p, size_t plen, uint32_t rights) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap) || !w32_check_path(m, p, plen, 0)) return -1;
    int ni = w32_node_find(m, p, plen);
    if (ni >= 0 && m->nodes[ni].is_dir) {
        m->last_err = JVM_PAL_EINVAL;
        return -1;
    }
    if (ni < 0) {
        if ((rights & JVM_VFS_RIGHT_WRITE) == 0U) {
            m->last_err = JVM_PAL_ENOENT;
            return -1;
        }
        for (int i = 0; i < 32; i++) {
            if (!m->nodes[i].used) {
                ni = i;
                break;
            }
        }
        if (ni < 0) {
            m->last_err = JVM_PAL_ENOMEM;
            return -1;
        }
        memset(&m->nodes[ni], 0, sizeof(m->nodes[ni]));
        m->nodes[ni].used = 1;
        memcpy(m->nodes[ni].path, p, plen);
        m->nodes[ni].path[plen] = '\0';
    }
    for (int i = 0; i < 16; i++) {
        if (!m->fds[i].used) {
            m->fds[i].used = 1;
            m->fds[i].id = m->next_fd++;
            m->fds[i].cap = cap;
            m->fds[i].rights = rights;
            m->fds[i].node_idx = ni;
            m->vfs_opens++;
            return m->fds[i].id;
        }
    }
    m->last_err = JVM_PAL_ENOMEM;
    return -1;
}

static int64_t w32_vfs_read(void *ctx, uint64_t cap, int64_t fd, uint64_t off, void *dst, size_t len) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap)) return -1;
    mock_vfs_fd_t *f = w32_find_fd(m, cap, fd);
    if (!f) { m->last_err = JVM_PAL_ENOENT; return -1; }
    if ((f->rights & JVM_VFS_RIGHT_READ) == 0U) { m->last_err = JVM_PAL_EPERM; return -1; }
    mock_vfs_node_t *n = &m->nodes[f->node_idx];
    if (off > n->size) { m->last_err = JVM_PAL_EINVAL; return -1; }
    size_t avail = n->size - (size_t)off;
    size_t to_read = (len < avail) ? len : avail;
    if (to_read > 0U) memcpy(dst, n->data + off, to_read);
    if (m->bad_read_overflow) return (int64_t)len + 1;
    return (int64_t)to_read;
}

static int64_t w32_vfs_write(void *ctx, uint64_t cap, int64_t fd, uint64_t off, const void *src, size_t len) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap)) return -1;
    mock_vfs_fd_t *f = w32_find_fd(m, cap, fd);
    if (!f) { m->last_err = JVM_PAL_ENOENT; return -1; }
    if ((f->rights & JVM_VFS_RIGHT_WRITE) == 0U) { m->last_err = JVM_PAL_EPERM; return -1; }
    mock_vfs_node_t *n = &m->nodes[f->node_idx];
    if (off + len > sizeof(n->data)) { m->last_err = JVM_PAL_ENOMEM; return -1; }
    size_t new_sz = (off + len > n->size) ? (size_t)(off + len) : n->size;
    size_t delta = new_sz - n->size;
    if (m->bytes_used + delta > m->byte_quota) { m->last_err = JVM_PAL_ENOMEM; return -1; }
    if (len > 0U) memcpy(n->data + off, src, len);
    n->size = new_sz;
    m->bytes_used += delta;
    if (m->bad_write_overflow) return (int64_t)len + 1;
    return (int64_t)len;
}

static int w32_vfs_stat(void *ctx, uint64_t cap, const char *p, size_t plen, jvm_vfs_stat_t *st) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap) || !w32_check_path(m, p, plen, 1)) return -1;
    if (plen == 0U) { st->is_dir = 1; st->reserved = 0; st->size = 0; return 0; }
    int ni = w32_node_find(m, p, plen);
    if (ni < 0) { m->last_err = JVM_PAL_ENOENT; return -1; }
    st->is_dir = (uint32_t)m->nodes[ni].is_dir;
    st->reserved = 0;
    st->size = (int64_t)m->nodes[ni].size;
    return 0;
}

static int w32_vfs_mkdir(void *ctx, uint64_t cap, const char *p, size_t plen) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap) || !w32_check_path(m, p, plen, 0)) return -1;
    if (w32_node_find(m, p, plen) >= 0) { m->last_err = JVM_PAL_EINVAL; return -1; }
    for (int i = 0; i < 32; i++) {
        if (!m->nodes[i].used) {
            memset(&m->nodes[i], 0, sizeof(m->nodes[i]));
            m->nodes[i].used = 1;
            m->nodes[i].is_dir = 1;
            memcpy(m->nodes[i].path, p, plen);
            m->nodes[i].path[plen] = '\0';
            return 0;
        }
    }
    m->last_err = JVM_PAL_ENOMEM;
    return -1;
}

static int64_t w32_vfs_list(void *ctx, uint64_t cap, const char *p, size_t plen,
                            jvm_vfs_dirent_t *out, size_t max_e, uint64_t *out_total) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap) || !w32_check_path(m, p, plen, 1)) return -1;
    if (m->bad_list_name_mode != 0 && max_e > 0U) {
        memset(&out[0], 0, sizeof(out[0]));
        if (m->bad_list_name_mode == 1) {
            out[0].name_len = JVM_VFS_NAME_MAX + 1U;
            memset(out[0].name, 'x', JVM_VFS_NAME_MAX + 1U);
        } else if (m->bad_list_name_mode == 2) {
            out[0].name_len = 3U;
            out[0].name[0] = 'a';
            out[0].name[1] = '\0';
            out[0].name[2] = 'b';
        } else if (m->bad_list_name_mode == 3) {
            out[0].name_len = 3U;
            memcpy(out[0].name, "a/b", 3U);
        } else {
            out[0].name_len = 2U;
            memcpy(out[0].name, "..", 2U);
        }
        if (out_total) *out_total = 1ULL;
        return 1;
    }
    if (plen > 0U) {
        int di = w32_node_find(m, p, plen);
        if (di < 0 || !m->nodes[di].is_dir) { m->last_err = JVM_PAL_ENOENT; return -1; }
    }
    size_t total = 0U, written = 0U;
    for (int i = 0; i < 32; i++) {
        if (!m->nodes[i].used) continue;
        const char *np = m->nodes[i].path;
        const char *child = NULL;
        if (plen == 0U) {
            if (strchr(np, '/') == NULL) child = np;
        } else {
            if (strlen(np) > plen + 1U && memcmp(np, p, plen) == 0 && np[plen] == '/' &&
                strchr(np + plen + 1U, '/') == NULL) {
                child = np + plen + 1U;
            }
        }
        if (child == NULL) continue;
        total++;
        if (written < max_e) {
            size_t cl = strlen(child);
            if (cl > JVM_VFS_NAME_MAX) cl = JVM_VFS_NAME_MAX;
            out[written].is_dir = (uint32_t)m->nodes[i].is_dir;
            out[written].name_len = (uint32_t)cl;
            out[written].size = (int64_t)m->nodes[i].size;
            memset(out[written].name, 0, sizeof(out[written].name));
            memcpy(out[written].name, child, cl);
            written++;
        }
    }
    if (out_total) *out_total = total;
    return (int64_t)written;
}

static int w32_vfs_rename(void *ctx, uint64_t cap, const char *op, size_t opl, const char *np, size_t npl) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap) || !w32_check_path(m, op, opl, 0) || !w32_check_path(m, np, npl, 0)) return -1;
    int ni = w32_node_find(m, op, opl);
    if (ni < 0) { m->last_err = JVM_PAL_ENOENT; return -1; }
    if (w32_node_find(m, np, npl) >= 0) { m->last_err = JVM_PAL_EINVAL; return -1; }
    memcpy(m->nodes[ni].path, np, npl);
    m->nodes[ni].path[npl] = '\0';
    return 0;
}

static int w32_vfs_truncate(void *ctx, uint64_t cap, int64_t fd, uint64_t new_sz) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap)) return -1;
    mock_vfs_fd_t *f = w32_find_fd(m, cap, fd);
    if (!f) { m->last_err = JVM_PAL_ENOENT; return -1; }
    if ((f->rights & JVM_VFS_RIGHT_WRITE) == 0U) { m->last_err = JVM_PAL_EPERM; return -1; }
    mock_vfs_node_t *n = &m->nodes[f->node_idx];
    if (new_sz > sizeof(n->data)) { m->last_err = JVM_PAL_ENOMEM; return -1; }
    if (new_sz > n->size) {
        size_t delta = (size_t)new_sz - n->size;
        if (m->bytes_used + delta > m->byte_quota) { m->last_err = JVM_PAL_ENOMEM; return -1; }
        memset(n->data + n->size, 0, delta);
        m->bytes_used += delta;
    } else {
        m->bytes_used -= (n->size - (size_t)new_sz);
    }
    n->size = (size_t)new_sz;
    return 0;
}

static int64_t w33_write_log(void *ctx, uint64_t cap, const void *buf, size_t len) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (cap != m->expected_log_cap || cap == 0ULL) {
        m->last_err = JVM_PAL_EPERM;
        return -1;
    }
    if (m->revoked) {
        m->last_err = JVM_PAL_EREVOKED;
        return -1;
    }
    if (len > JVM_LOG_MAX_LEN || (len > 0U && buf == NULL)) {
        m->last_err = JVM_PAL_EINVAL;
        return -1;
    }
    if (m->bad_write_overflow) {
        return (int64_t)len + 1;
    }
    if (m->log_len + len > sizeof(m->log_buf)) {
        m->last_err = JVM_PAL_ENOMEM;
        return -1;
    }
    if (len > 0U) {
        memcpy(m->log_buf + m->log_len, buf, len);
        m->log_len += len;
    }
    return (int64_t)len;
}

static int w32_vfs_close(void *ctx, uint64_t cap, int64_t fd) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap)) return -1;
    mock_vfs_fd_t *f = w32_find_fd(m, cap, fd);
    if (!f) { m->last_err = JVM_PAL_ENOENT; return -1; }
    f->used = 0;
    m->vfs_closes++;
    return 0;
}

static int w33_vfs_unlink(void *ctx, uint64_t cap, const char *p, size_t plen) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap) || !w32_check_path(m, p, plen, 0)) return -1;
    int ni = w32_node_find(m, p, plen);
    if (ni < 0) { m->last_err = JVM_PAL_ENOENT; return -1; }
    m->bytes_used -= m->nodes[ni].size;
    m->nodes[ni].used = 0;
    m->vfs_unlinks++;
    return 0;
}

static int w33_vfs_revoke(void *ctx, uint64_t cap) {
    mock_w32_ctx_t *m = (mock_w32_ctx_t *)ctx;
    if (!w32_check_cap(m, cap)) return -1;
    m->revoked = 1;
    m->vfs_revokes++;
    return 0;
}

int main(void) {
    printf("=== rbt-os capability-scoped JVM host test suite ===\n");

    test_malformed_classes();

    size_t arena_cap = 524288U;
    uint8_t *arena_buf = (uint8_t *)malloc(arena_cap);
    CHECK(arena_buf != NULL, "malloc arena");
    if (arena_buf == NULL) {
        return 1;
    }

    mock_cap_ctx_t cap_ctx;
    memset(&cap_ctx, 0, sizeof(cap_ctx));
    cap_ctx.clock_ns = 1000000ULL;
    cap_ctx.next_rand = 0x25U; /* 37 */
    cap_ctx.expected_pkg_cap = 0xCAFE1234ULL;

    jvm_caps_t caps;
    memset(&caps, 0, sizeof(caps));
    caps.ctx = &cap_ctx;
    caps.pkg_cap = cap_ctx.expected_pkg_cap;
    caps.allow_clock = 1U;
    caps.allow_random = 1U;
    caps.allow_pkg = 1U;
    caps.clock_now_ns = mock_clock;
    caps.get_random = mock_random;
    caps.pkg_open_asset = mock_pkg_open;

    static jvm_vm_t vm;
    CHECK(jvm_vm_init(&vm, arena_buf, arena_cap, &caps) == JVM_OK, "jvm_vm_init");

    static jvm_class_t c_base, c_derived, c_obj, c_arr, c_ctrl, c_myex, c_ex, c_cap;
    CHECK(load_class(&vm, &c_base, g_class_Base, sizeof(g_class_Base)) == 0, "load Base");
    CHECK(load_class(&vm, &c_derived, g_class_Derived, sizeof(g_class_Derived)) == 0, "load Derived");
    CHECK(load_class(&vm, &c_obj, g_class_ObjectTest, sizeof(g_class_ObjectTest)) == 0, "load ObjectTest");
    CHECK(load_class(&vm, &c_arr, g_class_ArrayTest, sizeof(g_class_ArrayTest)) == 0, "load ArrayTest");
    CHECK(load_class(&vm, &c_ctrl, g_class_ControlTest, sizeof(g_class_ControlTest)) == 0, "load ControlTest");
    CHECK(load_class(&vm, &c_myex, g_class_MyAppException, sizeof(g_class_MyAppException)) == 0, "load MyAppException");
    CHECK(load_class(&vm, &c_ex, g_class_ExceptionTest, sizeof(g_class_ExceptionTest)) == 0, "load ExceptionTest");
    CHECK(load_class(&vm, &c_cap, g_class_CapTest, sizeof(g_class_CapTest)) == 0, "load CapTest");

    jvm_val_t ret;
    jvm_val_t args[2];
    jvm_status_t rc;

    /* 1. Objects, inheritance, fields, virtual dispatch, statics, null checks. */
    rc = jvm_vm_invoke_static(&vm, "ObjectTest", "run", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 93, "ObjectTest.run() == 93");
    rc = jvm_vm_invoke_static(&vm, "ObjectTest", "getStaticCounter", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 47, "ObjectTest.getStaticCounter() == 47");
    rc = jvm_vm_invoke_static(&vm, "ObjectTest", "nullGetField", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "ObjectTest.nullGetField() catches NPE");
    rc = jvm_vm_invoke_static(&vm, "ObjectTest", "nullPutFieldUncaught", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/NullPointerException") == 0,
          "ObjectTest.nullPutFieldUncaught() propagates NPE");

    /* 2. Arrays & bounds/null/negative-size checks. */
    rc = jvm_vm_invoke_static(&vm, "ArrayTest", "sumSquares", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 80, "ArrayTest.sumSquares() == 80");
    rc = jvm_vm_invoke_static(&vm, "ArrayTest", "byteSignExtend", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == -5, "ArrayTest.byteSignExtend() == -5");

    args[0].kind = JVM_VAL_INT; args[0].v.i = 5;
    rc = jvm_vm_invoke_static(&vm, "ArrayTest", "oobCaught", "(I)I", args, 1, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 100, "ArrayTest.oobCaught(5) catches AIOOBE");
    args[0].v.i = -1;
    rc = jvm_vm_invoke_static(&vm, "ArrayTest", "oobCaught", "(I)I", args, 1, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 100, "ArrayTest.oobCaught(-1) catches AIOOBE");
    rc = jvm_vm_invoke_static(&vm, "ArrayTest", "negArraySizeCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "ArrayTest.negArraySizeCaught() == 1");
    rc = jvm_vm_invoke_static(&vm, "ArrayTest", "nullArrayLengthCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "ArrayTest.nullArrayLengthCaught() == 1");

    /* 3. Recursion, loops, branches, arithmetic, div-by-zero, INT_MIN/-1. */
    args[0].kind = JVM_VAL_INT; args[0].v.i = 10;
    rc = jvm_vm_invoke_static(&vm, "ControlTest", "fib", "(I)I", args, 1, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 55, "ControlTest.fib(10) == 55");
    args[0].v.i = 6;
    rc = jvm_vm_invoke_static(&vm, "ControlTest", "fact", "(I)I", args, 1, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 720, "ControlTest.fact(6) == 720");
    args[0].v.i = 10;
    rc = jvm_vm_invoke_static(&vm, "ControlTest", "loopSum", "(I)I", args, 1, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 55, "ControlTest.loopSum(10) == 55");

    args[0].kind = JVM_VAL_INT; args[0].v.i = INT32_MIN;
    args[1].kind = JVM_VAL_INT; args[1].v.i = -1;
    rc = jvm_vm_invoke_static(&vm, "ControlTest", "divSafe", "(II)I", args, 2, &ret);
    CHECK(rc == JVM_OK && ret.v.i == INT32_MIN, "INT_MIN / -1 == INT_MIN");
    rc = jvm_vm_invoke_static(&vm, "ControlTest", "remSafe", "(II)I", args, 2, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 0, "INT_MIN % -1 == 0");

    rc = jvm_vm_invoke_static(&vm, "ControlTest", "divZeroCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "ControlTest.divZeroCaught() == 1");
    rc = jvm_vm_invoke_static(&vm, "ControlTest", "branches", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "ControlTest.branches() == 1");

    vm.max_steps = 500U;
    rc = jvm_vm_invoke_static(&vm, "ControlTest", "infiniteLoop", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_STEP_LIMIT, "infiniteLoop stopped by step limit");
    vm.max_steps = JVM_DEFAULT_MAX_STEPS;

    /* 4. Exceptions & unwinding. */
    args[0].kind = JVM_VAL_INT; args[0].v.i = 123;
    rc = jvm_vm_invoke_static(&vm, "ExceptionTest", "outerCatch", "(I)I", args, 1, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 123, "cross-frame MyAppException unwind returns 123");
    rc = jvm_vm_invoke_static(&vm, "ExceptionTest", "catchAll", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 77, "catch-all handler returns 77");
    rc = jvm_vm_invoke_static(&vm, "ExceptionTest", "directThrowCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 55, "direct athrow RuntimeException caught");
    rc = jvm_vm_invoke_static(&vm, "ExceptionTest", "uncaught", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "MyAppException") == 0,
          "uncaught MyAppException propagates cleanly");

    /* 5. Capability grants (rbt.cap.*). */
    rc = jvm_vm_invoke_static(&vm, "CapTest", "callClock", "()J", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.kind == JVM_VAL_LONG && ret.v.l == 1001000LL,
          "rbt/cap/Clock.nowNs() returns monotonic ns");
    rc = jvm_vm_invoke_static(&vm, "CapTest", "callRandom", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 16037,
          "rbt/cap/Random.nextBytes(byte[16]) fills buffer");
    rc = jvm_vm_invoke_static(&vm, "CapTest", "callPkgOpen", "()J", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.kind == JVM_VAL_LONG && ret.v.l == 77LL &&
          cap_ctx.last_hash_hi == 0xF694CE8DD5ED3057ULL &&
          cap_ctx.last_hash_lo == 0x69B458AD8C5C2657ULL,
          "rbt/cap/Pkg.openAsset(long,long) matches pal-test hello.txt hash");
    rc = jvm_vm_invoke_static(&vm, "CapTest", "callPkgSize", "()J", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.l == 15LL, "rbt/cap/Pkg.lastAssetSize() == 15");

    /* 6. Ambient authority denials (strictly SecurityException). */
    rc = jvm_vm_invoke_static(&vm, "CapTest", "deniedFileInit", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "new java/io/File denied with SecurityException");
    rc = jvm_vm_invoke_static(&vm, "CapTest", "deniedFileInitDirect", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "java/io/File.<init> denied with SecurityException");
    rc = jvm_vm_invoke_static(&vm, "CapTest", "deniedRuntimeExec", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "java/lang/Runtime.exec denied with SecurityException");
    rc = jvm_vm_invoke_static(&vm, "CapTest", "deniedSocket", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1, "new java/net/Socket denied with SecurityException");
    rc = jvm_vm_invoke_static(&vm, "CapTest", "deniedFileUncaught", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
          "uncaught java/io/File denial propagates SecurityException");
    rc = jvm_vm_invoke_static(&vm, "CapTest", "deniedRuntimeExecUncaught", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
          "uncaught java/lang/Runtime.exec denial propagates SecurityException");

    /* 7. Revoked capability enforcement. */
    vm.caps.allow_clock = 0U;
    rc = jvm_vm_invoke_static(&vm, "CapTest", "callClock", "()J", NULL, 0, &ret);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
          "revoked Clock capability throws SecurityException");
    vm.caps.allow_random = 0U;
    rc = jvm_vm_invoke_static(&vm, "CapTest", "callRandom", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
          "revoked Random capability throws SecurityException");
    vm.caps.allow_pkg = 0U;
    rc = jvm_vm_invoke_static(&vm, "CapTest", "callPkgOpen", "()J", NULL, 0, &ret);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
          "revoked Pkg capability throws SecurityException");

    /* 8. Mark-sweep GC reclaims unreachable object slots. */
    CHECK(vm.objs_used > 0U, "objects allocated before GC");
    uint32_t reclaimed = jvm_vm_gc(&vm);
    CHECK(reclaimed > 0U && vm.objs_used <= 1U, "GC reclaimed unreachable object slots");

    /* 9. Wave 2 opcodes: anewarray/aastore/aaload, checkcast/instanceof,
     *    tableswitch/lookupswitch, swap/dup2. */
    static jvm_class_t c_w2, c_w2_bad;
    CHECK(load_class(&vm, &c_w2, g_class_Wave2Test, sizeof(g_class_Wave2Test)) == 0, "load Wave2Test");
    CHECK(load_class(&vm, &c_w2_bad, g_class_Wave2BadOps, sizeof(g_class_Wave2BadOps)) == 0, "load Wave2BadOps");

    rc = jvm_vm_invoke_static(&vm, "Wave2Test", "refArrayBasics", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 44,
          "Wave2Test.refArrayBasics() == 44");

    rc = jvm_vm_invoke_static(&vm, "Wave2Test", "refArrayNullAndOob", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 31,
          "Wave2Test.refArrayNullAndOob() == 31");

    rc = jvm_vm_invoke_static(&vm, "Wave2Test", "refArrayStoreCheck", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 31,
          "Wave2Test.refArrayStoreCheck() == 31");

    rc = jvm_vm_invoke_static(&vm, "Wave2Test", "castAndInstanceof", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave2Test.castAndInstanceof() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave2Test", "checkcastUncaught", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/ClassCastException") == 0,
          "checkcastUncaught throws ClassCastException");

    /* tableswitch including negative keys, boundary keys, default, and alignment padding. */
    struct { int32_t k; int32_t want; } ts_cases[] = {
        { -3, -1 }, { -2, 200 }, { -1, 100 }, { 0, 10 }, { 1, 20 }, { 2, 30 }, { 3, -1 }
    };
    for (size_t i = 0; i < sizeof(ts_cases) / sizeof(ts_cases[0]); i++) {
        args[0].kind = JVM_VAL_INT;
        args[0].v.i = ts_cases[i].k;
        rc = jvm_vm_invoke_static(&vm, "Wave2Test", "tableSwitchTest", "(I)I", args, 1, &ret);
        CHECK(rc == JVM_OK && ret.v.i == ts_cases[i].want, "tableSwitchTest case");
    }
    struct { int32_t k; int32_t want; } tsa_cases[] = {
        { -2, -7 }, { -1, 111 }, { 0, 222 }, { 1, 333 }, { 2, -7 }
    };
    for (size_t i = 0; i < sizeof(tsa_cases) / sizeof(tsa_cases[0]); i++) {
        args[0].kind = JVM_VAL_INT;
        args[0].v.i = tsa_cases[i].k;
        rc = jvm_vm_invoke_static(&vm, "Wave2Test", "tableSwitchAligned", "(I)I", args, 1, &ret);
        CHECK(rc == JVM_OK && ret.v.i == tsa_cases[i].want, "tableSwitchAligned case");
    }

    /* lookupswitch including INT32_MIN, negative, zero, sparse positive, and default. */
    struct { int32_t k; int32_t want; } ls_cases[] = {
        { INT32_MIN, 999 }, { -100, 11 }, { -1, -9 }, { 0, 22 }, { 42, 33 }, { 100000, 44 }, { 99, -9 }
    };
    for (size_t i = 0; i < sizeof(ls_cases) / sizeof(ls_cases[0]); i++) {
        args[0].kind = JVM_VAL_INT;
        args[0].v.i = ls_cases[i].k;
        rc = jvm_vm_invoke_static(&vm, "Wave2Test", "lookupSwitchTest", "(I)I", args, 1, &ret);
        CHECK(rc == JVM_OK && ret.v.i == ls_cases[i].want, "lookupSwitchTest case");
    }

    rc = jvm_vm_invoke_static(&vm, "Wave2Test", "swapDup2Test", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 107,
          "Wave2Test.swapDup2Test() == 107");

    /* ambient denial on anewarray (direct and nested array descriptor). */
    rc = jvm_vm_invoke_static(&vm, "Wave2Test", "anewarrayDeniedAmbient", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "anewarray java/io/File denied with SecurityException");
    rc = jvm_vm_invoke_static(&vm, "Wave2Test", "anewarrayDeniedAmbientNested", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "anewarray [Ljava/net/Socket; denied with SecurityException");

    /* 10. Malformed switch and anewarray negative tests. */
    struct { const char *name; jvm_status_t want; } bad_ops[] = {
        { "tableSwitchBadPad",        JVM_ERR_VERIFY },
        { "tableSwitchBadRange",      JVM_ERR_VERIFY },
        { "tableSwitchOverflowRange", JVM_ERR_VERIFY },
        { "tableSwitchBadTarget",     JVM_ERR_VERIFY },
        { "lookupSwitchNegPairs",     JVM_ERR_VERIFY },
        { "lookupSwitchUnsorted",     JVM_ERR_VERIFY },
        { "lookupSwitchBadTarget",    JVM_ERR_VERIFY },
        { "lookupSwitchBadPad",       JVM_ERR_VERIFY },
        { "anewarrayBadDesc",         JVM_ERR_VERIFY },
        { "anewarrayPrimitive",       JVM_ERR_VERIFY },
        { "anewarrayUnknown",         JVM_ERR_NOT_FOUND },
    };
    for (size_t i = 0; i < sizeof(bad_ops) / sizeof(bad_ops[0]); i++) {
        char msg[128];
        rc = jvm_vm_invoke_static(&vm, "Wave2BadOps", bad_ops[i].name, "()V", NULL, 0, NULL);
        snprintf(msg, sizeof(msg), "Wave2BadOps.%s rejected with %d", bad_ops[i].name, (int)bad_ops[i].want);
        CHECK(rc == bad_ops[i].want, msg);
    }

    /* 11. Free-list arena payload reclamation stress test in a tight 40 KiB arena. */
    {
        size_t small_cap = 40960U;
        uint8_t *small_buf = (uint8_t *)malloc(small_cap);
        CHECK(small_buf != NULL, "malloc small stress arena");
        if (small_buf != NULL) {
            static jvm_vm_t svm;
            static jvm_class_t sc_base, sc_derived, sc_w2;
            CHECK(jvm_vm_init(&svm, small_buf, small_cap, NULL) == JVM_OK, "small svm init");
            CHECK(load_class(&svm, &sc_base, g_class_Base, sizeof(g_class_Base)) == 0, "svm load Base");
            CHECK(load_class(&svm, &sc_derived, g_class_Derived, sizeof(g_class_Derived)) == 0, "svm load Derived");
            CHECK(load_class(&svm, &sc_w2, g_class_Wave2Test, sizeof(g_class_Wave2Test)) == 0, "svm load Wave2Test");

            /* 256 iterations * int[512] (2048 B) = 524,288 B (> 12x arena capacity). */
            args[0].kind = JVM_VAL_INT; args[0].v.i = 256;
            args[1].kind = JVM_VAL_INT; args[1].v.i = 512;
            rc = jvm_vm_invoke_static(&svm, "Wave2Test", "gcStressLoop", "(II)I", args, 2, &ret);
            int32_t expected_sum = 3 * ((255 * 256) / 2);
            CHECK(rc == JVM_OK && ret.v.i == expected_sum, "gcStressLoop checksum matches");
            CHECK(svm.bytes_allocated > small_cap * 12U, "gcStressLoop allocated >12x arena capacity");
            CHECK(svm.gc_runs > 0U, "gcStressLoop triggered automatic GC");

            /* Mixed-size live + dead fragmentation stress (tests free-list split & coalesce). */
            uint32_t gc_before = svm.gc_runs;
            args[0].kind = JVM_VAL_INT; args[0].v.i = 256;
            rc = jvm_vm_invoke_static(&svm, "Wave2Test", "gcMixedFragStress", "(I)I", args, 1, &ret);
            /* sum_{i=0..255} (i/4)*4 = 16 * sum_{k=0..63} k = 16 * 2016 = 32256 */
            CHECK(rc == JVM_OK && ret.v.i == 32256, "gcMixedFragStress checksum matches");
            CHECK(svm.gc_runs > gc_before, "gcMixedFragStress triggered GC reclamation");

            /* Verify free-list invariants (strictly ascending, disjoint, bounded). */
            int fl_ok = (svm.free_count <= JVM_MAX_FREE_BLOCKS);
            for (uint32_t i = 0U; i + 1U < svm.free_count; i++) {
                if (svm.free_list[i].size == 0U ||
                    svm.free_list[i].offset + svm.free_list[i].size >= svm.free_list[i + 1U].offset) {
                    fl_ok = 0;
                    break;
                }
            }
            CHECK(fl_ok, "free-list sorted, coalesced, and non-overlapping");

            (void)jvm_vm_gc(&svm);
            CHECK(svm.objs_used == 0U && svm.free_count == 0U,
                  "full GC after exit leaves zero leaked slots or free-list fragments");
            CHECK(svm.bytes_reclaimed == svm.bytes_allocated,
                  "every allocated payload byte accounted for and reclaimed");
            free(small_buf);
        }
    }

    /* 12. Wave 3: interfaces, invokeinterface, i2l/l2i, bitwise/shifts,
     *     ldc class literals, String helpers, and negative tests. */
    static jvm_class_t c_biface, c_siface, c_eiface;
    static jvm_class_t c_impla, c_implb, c_implbc, c_incomp, c_absm, c_unrel;
    static jvm_class_t c_w3, c_w3_bad;
    CHECK(load_class(&vm, &c_biface, g_class_BaseIface, sizeof(g_class_BaseIface)) == 0, "load BaseIface");
    CHECK(load_class(&vm, &c_siface, g_class_SubIface, sizeof(g_class_SubIface)) == 0, "load SubIface");
    CHECK(load_class(&vm, &c_eiface, g_class_ExtraIface, sizeof(g_class_ExtraIface)) == 0, "load ExtraIface");
    CHECK(load_class(&vm, &c_impla, g_class_ImplA, sizeof(g_class_ImplA)) == 0, "load ImplA");
    CHECK(load_class(&vm, &c_implb, g_class_ImplB, sizeof(g_class_ImplB)) == 0, "load ImplB");
    CHECK(load_class(&vm, &c_implbc, g_class_ImplBChild, sizeof(g_class_ImplBChild)) == 0, "load ImplBChild");
    CHECK(load_class(&vm, &c_incomp, g_class_IncompleteImpl, sizeof(g_class_IncompleteImpl)) == 0, "load IncompleteImpl");
    CHECK(load_class(&vm, &c_absm, g_class_AbstractMethodImpl, sizeof(g_class_AbstractMethodImpl)) == 0, "load AbstractMethodImpl");
    CHECK(load_class(&vm, &c_unrel, g_class_UnrelatedClass, sizeof(g_class_UnrelatedClass)) == 0, "load UnrelatedClass");
    CHECK(load_class(&vm, &c_w3, g_class_Wave3Test, sizeof(g_class_Wave3Test)) == 0, "load Wave3Test");
    CHECK(load_class(&vm, &c_w3_bad, g_class_Wave3BadOps, sizeof(g_class_Wave3BadOps)) == 0, "load Wave3BadOps");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceDispatch", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1291,
          "Wave3Test.interfaceDispatch() == 1291");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceCastAndInstanceof", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave3Test.interfaceCastAndInstanceof() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceNullCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "invokeinterface on null catches NullPointerException");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceAbstractMissingCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "invokeinterface missing impl catches AbstractMethodError");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceAbstractDeclCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "invokeinterface abstract decl catches IncompatibleClassChangeError");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceNotImplCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "invokeinterface non-implementing class catches IncompatibleClassChangeError");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceOnClassCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "invokeinterface targeting non-interface class catches IncompatibleClassChangeError");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceUncaughtNpe", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/NullPointerException") == 0,
          "uncaught invokeinterface NPE propagates cleanly");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceUncaughtAme", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/AbstractMethodError") == 0,
          "uncaught invokeinterface AbstractMethodError propagates cleanly");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "interfaceUncaughtIcce", "()V", NULL, 0, NULL);
    CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
          strcmp(vm.last_exception, "java/lang/IncompatibleClassChangeError") == 0,
          "uncaught invokeinterface IncompatibleClassChangeError propagates cleanly");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "bitwiseAndConvTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave3Test.bitwiseAndConvTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "longBitwiseTest", "()J", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.kind == JVM_VAL_LONG && ret.v.l == 0x1000000123456788LL,
          "Wave3Test.longBitwiseTest() == 0x1000000123456788L");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "ldcClassLiteralTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave3Test.ldcClassLiteralTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "ldcClassDeniedAmbient", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 3,
          "Wave3Test.ldcClassDeniedAmbient() == 3");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "stringHelpersTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave3Test.stringHelpersTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "stringCharAtOobCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 7,
          "Wave3Test.stringCharAtOobCaught() == 7");

    rc = jvm_vm_invoke_static(&vm, "Wave3Test", "stringNullCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 7,
          "Wave3Test.stringNullCaught() == 7");

    /* Wave 3 malformed invokeinterface / ldc negative tests. */
    struct { const char *name; jvm_status_t want; } w3_bad_ops[] = {
        { "invokeIfaceBadZero",    JVM_ERR_VERIFY },
        { "invokeIfaceZeroCount",  JVM_ERR_VERIFY },
        { "invokeIfaceBadCount",   JVM_ERR_VERIFY },
        { "invokeIfaceWrongCpTag", JVM_ERR_BAD_CP_INDEX },
        { "invokeIfaceUnknown",    JVM_ERR_NOT_FOUND },
        { "ldcBadClassDesc",       JVM_ERR_VERIFY },
        { "ldcUnknownClass",       JVM_ERR_NOT_FOUND },
    };
    for (size_t i = 0; i < sizeof(w3_bad_ops) / sizeof(w3_bad_ops[0]); i++) {
        char msg[128];
        rc = jvm_vm_invoke_static(&vm, "Wave3BadOps", w3_bad_ops[i].name, "()V", NULL, 0, NULL);
        snprintf(msg, sizeof(msg), "Wave3BadOps.%s rejected with %d", w3_bad_ops[i].name, (int)w3_bad_ops[i].want);
        CHECK(rc == w3_bad_ops[i].want, msg);
    }

    (void)jvm_vm_gc(&vm);

    /* 13. Wave 4: long arith/shifts, narrowing, acmp, wide, String.substring,
     *     StringBuilder (+ overflow), and malformed wide negative tests. */
    static jvm_class_t c_w4, c_w4_bad;
    CHECK(load_class(&vm, &c_w4, g_class_Wave4Test, sizeof(g_class_Wave4Test)) == 0, "load Wave4Test");
    CHECK(load_class(&vm, &c_w4_bad, g_class_Wave4BadOps, sizeof(g_class_Wave4BadOps)) == 0, "load Wave4BadOps");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "longArithTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
          "Wave4Test.longArithTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "longDivZeroCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 3,
          "Wave4Test.longDivZeroCaught() == 3");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "narrowingTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave4Test.narrowingTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "acmpTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave4Test.acmpTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "wideOpsTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave4Test.wideOpsTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "stringSubstringTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave4Test.stringSubstringTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "stringSubstringOobCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 31,
          "Wave4Test.stringSubstringOobCaught() == 31");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "stringBuilderTest", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave4Test.stringBuilderTest() == 1");

    rc = jvm_vm_invoke_static(&vm, "Wave4Test", "stringBuilderOverflowCaught", "()I", NULL, 0, &ret);
    CHECK(rc == JVM_OK && ret.v.i == 1,
          "Wave4Test.stringBuilderOverflowCaught() == 1");

    /* Wave 4 malformed wide opcode negative tests. */
    struct { const char *name; jvm_status_t want; } w4_bad_ops[] = {
        { "wideIloadOob",         JVM_ERR_VERIFY },
        { "wideIstoreOobMax",     JVM_ERR_VERIFY },
        { "wideAloadOob",         JVM_ERR_VERIFY },
        { "wideAstoreOob",        JVM_ERR_VERIFY },
        { "wideIincOob",          JVM_ERR_VERIFY },
        { "wideUnsupportedSubop", JVM_ERR_UNSUPPORTED_OP },
    };
    for (size_t i = 0; i < sizeof(w4_bad_ops) / sizeof(w4_bad_ops[0]); i++) {
        char msg[128];
        rc = jvm_vm_invoke_static(&vm, "Wave4BadOps", w4_bad_ops[i].name, "()V", NULL, 0, NULL);
        snprintf(msg, sizeof(msg), "Wave4BadOps.%s rejected with %d", w4_bad_ops[i].name, (int)w4_bad_ops[i].want);
        CHECK(rc == w4_bad_ops[i].want, msg);
    }

    /* 14. Wave 4: StringBuilder + substring GC root safety stress in a tight arena. */
    {
        size_t sb_cap = 32768U;
        uint8_t *sb_buf = (uint8_t *)malloc(sb_cap);
        CHECK(sb_buf != NULL, "malloc sb gc stress arena");
        if (sb_buf != NULL) {
            static jvm_vm_t sbvm;
            static jvm_class_t sbc_w4;
            CHECK(jvm_vm_init(&sbvm, sb_buf, sb_cap, NULL) == JVM_OK, "sbvm init");
            CHECK(load_class(&sbvm, &sbc_w4, g_class_Wave4Test, sizeof(g_class_Wave4Test)) == 0, "sbvm load Wave4Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 200;
            rc = jvm_vm_invoke_static(&sbvm, "Wave4Test", "stringBuilderGcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.v.i == 20000, "stringBuilderGcStress checksum == 20000");
            CHECK(sbvm.bytes_allocated > sb_cap * 2U, "stringBuilderGcStress allocated >2x arena");
            CHECK(sbvm.gc_runs > 0U, "stringBuilderGcStress triggered GC");

            (void)jvm_vm_gc(&sbvm);
            CHECK(sbvm.objs_used == 0U && sbvm.free_count == 0U,
                  "sbvm GC leaves zero leaked slots or fragments");
            CHECK(sbvm.bytes_reclaimed == sbvm.bytes_allocated,
                  "sbvm every allocated payload byte reclaimed");
            free(sb_buf);
        }
    }

    /* 15. Wave 4: capability-scoped Packages/1 class loader (jvm_load_class_from_cap). */
    {
        size_t pkg_arena_cap = 65536U;
        uint8_t *pkg_arena = (uint8_t *)malloc(pkg_arena_cap);
        CHECK(pkg_arena != NULL, "malloc pkg loader arena");
        if (pkg_arena != NULL) {
            const uint64_t DEMO_HI = 0x1122334455667788ULL;
            const uint64_t DEMO_LO = 0x99AABBCCDDEEFF00ULL;
            const uint64_t BAD_HI  = 0xBAD0BAD0BAD0BAD0ULL;
            const uint64_t BAD_LO  = 0x0000000000000001ULL;
            const uint64_t EVIL_HI = 0xEEEE111122223333ULL;
            const uint64_t EVIL_LO = 0x4444555566667777ULL;
            const uint64_t VALID_CAP = 0x50A1BEEFULL;

            mock_pkg_entry_t entries[] = {
                { DEMO_HI, DEMO_LO, g_class_CapLoadedDemo, sizeof(g_class_CapLoadedDemo) },
                { BAD_HI,  BAD_LO,  g_bad_BadMagic,        sizeof(g_bad_BadMagic) },
                { EVIL_HI, EVIL_LO, g_class_EvilAmbient,   sizeof(g_class_EvilAmbient) },
            };
            mock_pkg_store_t store;
            memset(&store, 0, sizeof(store));
            store.valid_cap = VALID_CAP;
            store.entries = entries;
            store.count = sizeof(entries) / sizeof(entries[0]);

            jvm_caps_t pcaps;
            memset(&pcaps, 0, sizeof(pcaps));
            pcaps.ctx = &store;
            pcaps.pkg_cap = VALID_CAP;
            pcaps.allow_pkg = 1U;
            pcaps.pkg_read_class = mock_pkg_read_class;

            static jvm_vm_t pvm;
            CHECK(jvm_vm_init(&pvm, pkg_arena, pkg_arena_cap, &pcaps) == JVM_OK, "pvm init");

            size_t base_used = pvm.arena.used;
            /* Unknown 128-bit hash -> JVM_ERR_NOT_FOUND, arena rolled back. */
            rc = jvm_load_class_from_cap(&pvm, VALID_CAP, 0xDEADBEEFULL, 0x1234ULL, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_NOT_FOUND && pvm.arena.used == base_used,
                  "unknown package hash rejected with JVM_ERR_NOT_FOUND and no arena leak");

            /* Wrong pkg_cap -> JVM_ERR_ACCESS_DENIED + SecurityException. */
            rc = jvm_load_class_from_cap(&pvm, 0x9999ULL, DEMO_HI, DEMO_LO, mock_pkg_read_class, &store, NULL);
            CHECK(rc == JVM_ERR_ACCESS_DENIED &&
                  strcmp(pvm.last_exception, "java/lang/SecurityException") == 0 &&
                  pvm.arena.used == base_used,
                  "wrong pkg_cap denied with JVM_ERR_ACCESS_DENIED");

            /* Zero pkg_cap -> JVM_ERR_ACCESS_DENIED. */
            rc = jvm_load_class_from_cap(&pvm, 0ULL, DEMO_HI, DEMO_LO, mock_pkg_read_class, &store, NULL);
            CHECK(rc == JVM_ERR_ACCESS_DENIED &&
                  strcmp(pvm.last_exception, "java/lang/SecurityException") == 0,
                  "zero pkg_cap denied with JVM_ERR_ACCESS_DENIED");

            /* Revoked allow_pkg -> JVM_ERR_ACCESS_DENIED. */
            pvm.caps.allow_pkg = 0U;
            rc = jvm_load_class_from_cap(&pvm, VALID_CAP, DEMO_HI, DEMO_LO, mock_pkg_read_class, &store, NULL);
            CHECK(rc == JVM_ERR_ACCESS_DENIED &&
                  strcmp(pvm.last_exception, "java/lang/SecurityException") == 0,
                  "revoked allow_pkg denied with JVM_ERR_ACCESS_DENIED");
            pvm.caps.allow_pkg = 1U;

            /* Missing callback -> JVM_ERR_ACCESS_DENIED. */
            pvm.caps.pkg_read_class = NULL;
            rc = jvm_load_class_from_cap(&pvm, VALID_CAP, DEMO_HI, DEMO_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_ACCESS_DENIED &&
                  strcmp(pvm.last_exception, "java/lang/SecurityException") == 0,
                  "NULL pkg_read_class denied with JVM_ERR_ACCESS_DENIED");
            pvm.caps.pkg_read_class = mock_pkg_read_class;

            /* Malformed .class in package store -> JVM_ERR_MAGIC, arena rolled back. */
            rc = jvm_load_class_from_cap(&pvm, VALID_CAP, BAD_HI, BAD_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_MAGIC && pvm.arena.used == base_used,
                  "malformed package .class rejected and arena rolled back");

            /* Ambient package class (java/io/EvilAmbient) -> JVM_ERR_ACCESS_DENIED, arena rolled back. */
            rc = jvm_load_class_from_cap(&pvm, VALID_CAP, EVIL_HI, EVIL_LO, mock_pkg_read_class, &store, NULL);
            CHECK(rc == JVM_ERR_ACCESS_DENIED &&
                  strcmp(pvm.last_exception, "java/lang/SecurityException") == 0 &&
                  pvm.arena.used == base_used,
                  "ambient java/io/EvilAmbient package class denied");

            /* Valid capability load via stack-local out_cls (must not leave dangling pointer). */
            {
                jvm_class_t local_copy;
                rc = jvm_load_class_from_cap(&pvm, VALID_CAP, DEMO_HI, DEMO_LO,
                                             mock_pkg_read_class, &store, &local_copy);
                CHECK(rc == JVM_OK && store.last_cap == VALID_CAP &&
                      store.last_hi == DEMO_HI && store.last_lo == DEMO_LO,
                      "valid CapLoadedDemo loaded via capability hook");
            }

            /* Duplicate load rejected without leaking arena bytes. */
            size_t after_load_used = pvm.arena.used;
            rc = jvm_load_class_from_cap(&pvm, VALID_CAP, DEMO_HI, DEMO_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_BAD_CLASS && pvm.arena.used == after_load_used,
                  "duplicate capability class load rejected with arena rollback");

            /* Execute methods on capability-loaded class (including StringBuilder). */
            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 6;
            rc = jvm_vm_invoke_static(&pvm, "CapLoadedDemo", "compute", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45,
                  "CapLoadedDemo.compute(6) == 45");
            rc = jvm_vm_invoke_static(&pvm, "CapLoadedDemo", "verifyTag", "()I", NULL, 0, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
                  "CapLoadedDemo.verifyTag() == 1");

            (void)jvm_vm_gc(&pvm);
            CHECK(pvm.objs_used == 0U && pvm.free_count == 0U,
                  "pvm GC leaves zero leaked slots or fragments");
            free(pkg_arena);
        }
    }

    /* 16. Wave 5: dup_x1, dup_x2, strict pop2/lcmp, multianewarray,
     *     String indexOf/valueOf/startsWith/endsWith, StringBuilder append(J/C),
     *     negative tests, and multianewarray GC stress. */
    {
        static jvm_class_t c_w5, c_w5_bad;
        CHECK(load_class(&vm, &c_w5, g_class_Wave5Test, sizeof(g_class_Wave5Test)) == 0, "load Wave5Test");
        CHECK(load_class(&vm, &c_w5_bad, g_class_Wave5BadOps, sizeof(g_class_Wave5BadOps)) == 0, "load Wave5BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave5Test", "dupX1Test", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave5Test.dupX1Test() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave5Test", "dupX2Test", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave5Test.dupX2Test() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave5Test", "pop2AndLcmpTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave5Test.pop2AndLcmpTest() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave5Test", "multiNewArrayTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave5Test.multiNewArrayTest() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave5Test", "multiNewArrayErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 31,
              "Wave5Test.multiNewArrayErrorsCaught() == 31");

        rc = jvm_vm_invoke_static(&vm, "Wave5Test", "stringOpsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave5Test.stringOpsTest() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave5Test", "stringOpsNullCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 7,
              "Wave5Test.stringOpsNullCaught() == 7");

        rc = jvm_vm_invoke_static(&vm, "Wave5Test", "stringBuilderW5Test", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave5Test.stringBuilderW5Test() == 1");

        struct { const char *name; jvm_status_t want; } w5_bad_ops[] = {
            { "dupX1WithLong",                JVM_ERR_VERIFY },
            { "dupX1Underflow",               JVM_ERR_STACK_UNDERFLOW },
            { "dupX2LongTop",                 JVM_ERR_VERIFY },
            { "dupX2Cat1Cat1Long",            JVM_ERR_VERIFY },
            { "pop2MismatchedPair",           JVM_ERR_VERIFY },
            { "lcmpWithInt",                  JVM_ERR_VERIFY },
            { "multiNewArrayZeroDims",        JVM_ERR_VERIFY },
            { "multiNewArrayTooManyDims",     JVM_ERR_VERIFY },
            { "multiNewArrayNonArrayDesc",    JVM_ERR_VERIFY },
            { "multiNewArrayBadDesc",         JVM_ERR_VERIFY },
            { "multiNewArrayUnknownClass",    JVM_ERR_NOT_FOUND },
            { "multiNewArrayUnsupportedPrim", JVM_ERR_UNSUPPORTED_OP },
            { "multiNewArrayUnderflow",       JVM_ERR_STACK_UNDERFLOW },
        };
        for (size_t i = 0; i < sizeof(w5_bad_ops) / sizeof(w5_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave5BadOps", w5_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave5BadOps.%s rejected with %d",
                     w5_bad_ops[i].name, (int)w5_bad_ops[i].want);
            CHECK(rc == w5_bad_ops[i].want, msg);
        }

        /* multianewarray GC stress in a tight arena (forces both slot & payload GC). */
        size_t ma_cap = 20480U;
        uint8_t *ma_buf = (uint8_t *)malloc(ma_cap);
        CHECK(ma_buf != NULL, "malloc multianewarray gc stress arena");
        if (ma_buf != NULL) {
            static jvm_vm_t mavm;
            static jvm_class_t mac_w5;
            CHECK(jvm_vm_init(&mavm, ma_buf, ma_cap, NULL) == JVM_OK, "mavm init");
            CHECK(load_class(&mavm, &mac_w5, g_class_Wave5Test, sizeof(g_class_Wave5Test)) == 0,
                  "mavm load Wave5Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&mavm, "Wave5Test", "multiNewArrayGcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "multiNewArrayGcStress(300) == 45150");
            CHECK(mavm.gc_runs > 0U, "multiNewArrayGcStress triggered GC");
            CHECK(mavm.bytes_allocated > ma_cap, "multiNewArrayGcStress allocated > arena size");

            (void)jvm_vm_gc(&mavm);
            CHECK(mavm.objs_used == 0U && mavm.free_count == 0U,
                  "mavm GC leaves zero leaked slots or fragments");
            CHECK(mavm.bytes_reclaimed == mavm.bytes_allocated,
                  "mavm every allocated payload byte reclaimed");
            free(ma_buf);
        }
    }

    /* 17. Wave 6: java/util/Arrays.copyOf/fill, char[]/short[]/long[] primitive arrays,
     *     negative tests, tight-arena GC stress, and PAL asset-reader adapter mocks. */
    {
        static jvm_class_t c_w6, c_w6_bad;
        CHECK(load_class(&vm, &c_w6, g_class_Wave6Test, sizeof(g_class_Wave6Test)) == 0, "load Wave6Test");
        CHECK(load_class(&vm, &c_w6_bad, g_class_Wave6BadOps, sizeof(g_class_Wave6BadOps)) == 0, "load Wave6BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave6Test", "arraysCopyOfIntTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave6Test.arraysCopyOfIntTest() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave6Test", "arraysCopyOfByteTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave6Test.arraysCopyOfByteTest() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave6Test", "arraysCopyOfObjectTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave6Test.arraysCopyOfObjectTest() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave6Test", "arraysFillTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave6Test.arraysFillTest() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave6Test", "arraysErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 255,
              "Wave6Test.arraysErrorsCaught() == 255");

        rc = jvm_vm_invoke_static(&vm, "Wave6Test", "primArraysCharShortLongTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave6Test.primArraysCharShortLongTest() == 1");

        rc = jvm_vm_invoke_static(&vm, "Wave6Test", "primArrayErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 511,
              "Wave6Test.primArrayErrorsCaught() == 511");

        struct { const char *name; jvm_status_t want; } w6_bad_ops[] = {
            { "caloadOnIntArray",      JVM_ERR_VERIFY },
            { "saloadOnCharArray",     JVM_ERR_VERIFY },
            { "laloadOnIntArray",      JVM_ERR_VERIFY },
            { "castoreOnShortArray",   JVM_ERR_VERIFY },
            { "sastoreOnLongArray",    JVM_ERR_VERIFY },
            { "lastoreWithInt",        JVM_ERR_VERIFY },
            { "copyOfIntOnByteArray",  JVM_ERR_VERIFY },
            { "copyOfByteOnBoolArray", JVM_ERR_VERIFY },
            { "fillByteOnBoolArray",   JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w6_bad_ops) / sizeof(w6_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", w6_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave6BadOps.%s rejected with %d",
                     w6_bad_ops[i].name, (int)w6_bad_ops[i].want);
            CHECK(rc == w6_bad_ops[i].want, msg);
        }

        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied");

        /* Tight-arena GC stress for [C, [S, [J and operand-stack-rooted Arrays.copyOf. */
        size_t w6_cap = 16384U;
        uint8_t *w6_buf = (uint8_t *)malloc(w6_cap);
        CHECK(w6_buf != NULL, "malloc w6 gc stress arena");
        if (w6_buf != NULL) {
            static jvm_vm_t w6vm;
            static jvm_class_t w6c;
            CHECK(jvm_vm_init(&w6vm, w6_buf, w6_cap, NULL) == JVM_OK, "w6vm init");
            CHECK(load_class(&w6vm, &w6c, g_class_Wave6Test, sizeof(g_class_Wave6Test)) == 0,
                  "w6vm load Wave6Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 400;
            rc = jvm_vm_invoke_static(&w6vm, "Wave6Test", "primArraysGcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 80200,
                  "primArraysGcStress(400) == 80200");
            CHECK(w6vm.gc_runs > 0U, "primArraysGcStress triggered GC");
            CHECK(w6vm.bytes_allocated > w6_cap, "primArraysGcStress allocated > arena size");

            (void)jvm_vm_gc(&w6vm);
            CHECK(w6vm.objs_used == 0U && w6vm.free_count == 0U &&
                  w6vm.bytes_reclaimed == w6vm.bytes_allocated,
                  "w6vm primArraysGcStress reclaimed 100% of slots and payload bytes");

            uint32_t prev_gc = w6vm.gc_runs;
            uint64_t prev_alloc = w6vm.bytes_allocated;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w6vm, "Wave6Test", "copyOfGcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "copyOfGcStress(300) == 45150");
            CHECK(w6vm.gc_runs > prev_gc, "copyOfGcStress triggered GC while src on stack");
            CHECK(w6vm.bytes_allocated - prev_alloc > w6_cap,
                  "copyOfGcStress allocated > arena size");

            (void)jvm_vm_gc(&w6vm);
            CHECK(w6vm.objs_used == 0U && w6vm.free_count == 0U &&
                  w6vm.bytes_reclaimed == w6vm.bytes_allocated,
                  "w6vm copyOfGcStress reclaimed 100% of slots and payload bytes");
            free(w6_buf);
        }

        /* Mock PAL asset-reader adapter tests (open/read/close lifecycle & fault injection). */
        size_t ad_cap = 32768U;
        uint8_t *ad_arena = (uint8_t *)malloc(ad_cap);
        CHECK(ad_arena != NULL, "malloc adapter arena");
        if (ad_arena != NULL) {
            static jvm_vm_t avm;
            uint8_t scratch[4096];
            mock_asset_ctx_t mctx;
            jvm_pkg_asset_adapter_t ad;
            const uint64_t CAP_ID = 0x55ULL;
            const uint64_t H_HI = 0xAAAABBBBCCCCDDDDULL;
            const uint64_t H_LO = 0x1111222233334444ULL;

            memset(&mctx, 0, sizeof(mctx));
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 1;
            mctx.data = g_class_CapLoadedDemo;
            mctx.data_len = sizeof(g_class_CapLoadedDemo);
            mctx.declared_size = sizeof(g_class_CapLoadedDemo);
            mctx.max_read = 17U; /* force short chunked reads */

            memset(&ad, 0, sizeof(ad));
            ad.io_ctx = &mctx;
            ad.buf = scratch;
            ad.buf_cap = sizeof(scratch);
            ad.chunk_size = 31U;
            ad.get_errno = mock_asset_get_err;
            ad.open_asset = mock_asset_open;
            ad.read_asset = mock_asset_read;
            ad.close_asset = mock_asset_close;

            jvm_caps_t acaps;
            memset(&acaps, 0, sizeof(acaps));
            acaps.ctx = &ad;
            acaps.pkg_cap = CAP_ID;
            acaps.allow_pkg = 1U;
            acaps.pkg_read_class = jvm_pkg_read_via_asset_api;
            CHECK(jvm_vm_init(&avm, ad_arena, ad_cap, &acaps) == JVM_OK, "avm init");
            size_t base_used = avm.arena.used;

            /* 1) Zero/wrong pkg_cap fails before open_asset is ever invoked. */
            rc = jvm_load_class_from_cap(&avm, 0ULL, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_ACCESS_DENIED && mctx.open_calls == 0 && mctx.close_calls == 0,
                  "adapter rejects zero pkg_cap without calling open");

            /* 2) Chunked short-read load of CapLoadedDemo succeeds & closes handle cleanly. */
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_OK && mctx.open_calls == 1 && mctx.read_calls > 2 &&
                  mctx.close_calls == 1 && !mctx.handle_open &&
                  ad.last_err == 0 && ad.close_err == 0,
                  "adapter chunked short-read loads CapLoadedDemo and closes handle");
            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 6;
            rc = jvm_vm_invoke_static(&avm, "CapLoadedDemo", "compute", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45,
                  "adapter-loaded CapLoadedDemo.compute(6) == 45");
            rc = jvm_vm_invoke_static(&avm, "CapLoadedDemo", "verifyTag", "()I", NULL, 0, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
                  "adapter-loaded CapLoadedDemo.verifyTag() == 1");
            size_t after_demo = avm.arena.used;
            CHECK(after_demo > base_used, "adapter-loaded class stored in avm arena");

            /* 3) Missing asset (RBT_ENOENT = 2), RBT_ENOSYS = 38, RBT_EPERM = 1. */
            int err_cases[] = { 2, 38, 1 };
            for (size_t i = 0; i < 3U; i++) {
                memset(&mctx, 0, sizeof(mctx));
                mctx.mode = MOCK_ASSET_OPEN_ERR;
                mctx.open_errno = err_cases[i];
                mctx.expect_cap = CAP_ID;
                mctx.next_handle = 1;
                rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
                CHECK(rc == JVM_ERR_NOT_FOUND && ad.last_err == err_cases[i] &&
                      mctx.open_calls == 1 && mctx.close_calls == 0 &&
                      avm.arena.used == after_demo,
                      "adapter captures open_asset errno without calling close or leaking arena");
            }

            /* 4) Zero handle from open_asset rejected without calling close_asset. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_ZERO_HANDLE;
            mctx.expect_cap = CAP_ID;
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_NOT_FOUND && mctx.open_calls == 1 && mctx.close_calls == 0,
                  "adapter rejects handle == 0 without calling close");

            /* 5) Zero-size asset -> JVM_ERR_TRUNCATED + guaranteed close. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_ZERO_SIZE;
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 10;
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_TRUNCATED && mctx.close_calls == 1 && !mctx.handle_open,
                  "adapter rejects zero-size asset and closes handle");

            /* 6) Oversized asset -> JVM_ERR_LIMIT + guaranteed close. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_OVERSIZE;
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 11;
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_LIMIT && mctx.close_calls == 1 && !mctx.handle_open,
                  "adapter rejects oversized asset and closes handle");

            /* 7) Early EOF mid-stream -> JVM_ERR_TRUNCATED + guaranteed close. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_EARLY_EOF;
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 12;
            mctx.data = g_class_CapLoadedDemo;
            mctx.data_len = sizeof(g_class_CapLoadedDemo);
            mctx.declared_size = sizeof(g_class_CapLoadedDemo);
            mctx.max_read = 17U;
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_TRUNCATED && mctx.close_calls == 1 && !mctx.handle_open,
                  "adapter rejects early EOF and closes handle");

            /* 8) Over-read (n > want) -> JVM_ERR_OVERFLOW + guaranteed close. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_OVERREAD;
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 13;
            mctx.data = g_class_CapLoadedDemo;
            mctx.data_len = sizeof(g_class_CapLoadedDemo);
            mctx.declared_size = sizeof(g_class_CapLoadedDemo);
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_OVERFLOW && mctx.close_calls == 1 && !mctx.handle_open,
                  "adapter rejects read_asset returning > want and closes handle");

            /* 9) Grown asset (EOF probe returns > 0) -> JVM_ERR_OVERFLOW + guaranteed close. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_GROWN_EOF;
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 14;
            mctx.data = g_class_CapLoadedDemo;
            mctx.data_len = sizeof(g_class_CapLoadedDemo);
            mctx.declared_size = sizeof(g_class_CapLoadedDemo);
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_OVERFLOW && mctx.close_calls == 1 && !mctx.handle_open,
                  "adapter rejects grown asset at EOF probe and closes handle");

            /* 10) Read error mid-stream -> captures read errno + guaranteed close. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_READ_ERR;
            mctx.read_errno = 22;
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 15;
            mctx.data = g_class_CapLoadedDemo;
            mctx.data_len = sizeof(g_class_CapLoadedDemo);
            mctx.declared_size = sizeof(g_class_CapLoadedDemo);
            mctx.max_read = 17U;
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_NOT_FOUND && ad.last_err == 22 &&
                  mctx.close_calls == 1 && !mctx.handle_open,
                  "adapter captures read error errno and closes handle");

            /* 11) Close error after valid read -> fails cleanly and records close_err. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_CLOSE_ERR;
            mctx.close_errno = 22;
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 16;
            mctx.data = g_class_CapLoadedDemo;
            mctx.data_len = sizeof(g_class_CapLoadedDemo);
            mctx.declared_size = sizeof(g_class_CapLoadedDemo);
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_NOT_FOUND && ad.close_err == 22 &&
                  mctx.close_calls == 1 && avm.arena.used == after_demo,
                  "adapter reports close_asset failure and rejects load");

            /* 12) Ambient EvilAmbient loaded via adapter -> denied with SecurityException + closed. */
            memset(&mctx, 0, sizeof(mctx));
            mctx.mode = MOCK_ASSET_OK;
            mctx.expect_cap = CAP_ID;
            mctx.next_handle = 17;
            mctx.data = g_class_EvilAmbient;
            mctx.data_len = sizeof(g_class_EvilAmbient);
            mctx.declared_size = sizeof(g_class_EvilAmbient);
            rc = jvm_load_class_from_cap(&avm, CAP_ID, H_HI, H_LO, NULL, NULL, NULL);
            CHECK(rc == JVM_ERR_ACCESS_DENIED &&
                  strcmp(avm.last_exception, "java/lang/SecurityException") == 0 &&
                  mctx.close_calls == 1 && !mctx.handle_open &&
                  avm.arena.used == after_demo,
                  "adapter denies EvilAmbient class, closes handle, and rolls back arena");

            (void)jvm_vm_gc(&avm);
            CHECK(avm.objs_used == 0U && avm.free_count == 0U,
                  "avm GC leaves zero leaked slots or fragments");
            free(ad_arena);
        }
    }

    /* ===== Wave 7: Arrays.copyOf([C/[S/[J), Arrays.equals([I/[B), String.compareTo/trim, Integer.parseInt ===== */
    {
        static jvm_class_t c_w7, c_w7_bad;
        CHECK(load_class(&vm, &c_w7, g_class_Wave7Test, sizeof(g_class_Wave7Test)) == 0, "load Wave7Test");
        CHECK(load_class(&vm, &c_w7_bad, g_class_Wave7BadOps, sizeof(g_class_Wave7BadOps)) == 0, "load Wave7BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave7Test", "arraysCopyOfExtraTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave7Test.arraysCopyOfExtraTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave7Test", "arraysEqualsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave7Test.arraysEqualsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave7Test", "arraysExtraErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 63,
              "Wave7Test.arraysExtraErrorsCaught() == 63");
        rc = jvm_vm_invoke_static(&vm, "Wave7Test", "stringCompareToTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave7Test.stringCompareToTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave7Test", "stringTrimTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave7Test.stringTrimTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave7Test", "stringErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 3,
              "Wave7Test.stringErrorsCaught() == 3");
        rc = jvm_vm_invoke_static(&vm, "Wave7Test", "integerParseIntTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave7Test.integerParseIntTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave7Test", "integerParseIntErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 65535,
              "Wave7Test.integerParseIntErrorsCaught() == 65535");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w7_bad_ops[] = {
            { "copyOfCharOnShortArray",    JVM_ERR_VERIFY },
            { "copyOfShortOnCharArray",    JVM_ERR_VERIFY },
            { "copyOfLongOnIntArray",      JVM_ERR_VERIFY },
            { "equalsIntOnByteArray",      JVM_ERR_VERIFY },
            { "equalsByteOnBoolArray",     JVM_ERR_VERIFY },
            { "equalsByteOnOneNullOneBool", JVM_ERR_VERIFY },
            { "compareToWithObject",       JVM_ERR_VERIFY },
            { "parseIntWithObject",        JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w7_bad_ops) / sizeof(w7_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave7BadOps", w7_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave7BadOps.%s rejected with %d",
                     w7_bad_ops[i].name, (int)w7_bad_ops[i].want);
            CHECK(rc == w7_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for copyOf([C/[S/[J), String.trim(), Integer.parseInt(). */
        size_t w7_cap = 16384U;
        uint8_t *w7_buf = (uint8_t *)malloc(w7_cap);
        CHECK(w7_buf != NULL, "malloc w7 gc stress arena");
        if (w7_buf != NULL) {
            static jvm_vm_t w7vm;
            static jvm_class_t w7c;
            CHECK(jvm_vm_init(&w7vm, w7_buf, w7_cap, NULL) == JVM_OK, "w7vm init");
            CHECK(load_class(&w7vm, &w7c, g_class_Wave7Test, sizeof(g_class_Wave7Test)) == 0,
                  "w7vm load Wave7Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w7vm, "Wave7Test", "wave7GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave7GcStress(300) == 45150");
            CHECK(w7vm.gc_runs > 0U, "wave7GcStress triggered GC");
            CHECK(w7vm.bytes_allocated > w7_cap, "wave7GcStress allocated > arena size");

            (void)jvm_vm_gc(&w7vm);
            CHECK(w7vm.objs_used == 0U && w7vm.free_count == 0U &&
                  w7vm.bytes_reclaimed == w7vm.bytes_allocated,
                  "w7vm wave7GcStress reclaimed 100% of slots and payload bytes");
            free(w7_buf);
        }
    }

    /* ===== Wave 8: Arrays.equals/fill([C/[S/[J), Long.parseLong, String.replace/toUpperCase/toLowerCase ===== */
    {
        static jvm_class_t c_w8, c_w8_bad;
        CHECK(load_class(&vm, &c_w8, g_class_Wave8Test, sizeof(g_class_Wave8Test)) == 0, "load Wave8Test");
        CHECK(load_class(&vm, &c_w8_bad, g_class_Wave8BadOps, sizeof(g_class_Wave8BadOps)) == 0, "load Wave8BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave8Test", "arraysEqualsExtraTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave8Test.arraysEqualsExtraTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave8Test", "arraysFillExtraTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave8Test.arraysFillExtraTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave8Test", "arraysFillExtraErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 7,
              "Wave8Test.arraysFillExtraErrorsCaught() == 7");
        rc = jvm_vm_invoke_static(&vm, "Wave8Test", "longParseLongTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave8Test.longParseLongTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave8Test", "longParseLongErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 65535,
              "Wave8Test.longParseLongErrorsCaught() == 65535");
        rc = jvm_vm_invoke_static(&vm, "Wave8Test", "stringReplaceTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave8Test.stringReplaceTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave8Test", "stringCaseTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave8Test.stringCaseTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave8Test", "stringW8ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 7,
              "Wave8Test.stringW8ErrorsCaught() == 7");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w8_bad_ops[] = {
            { "equalsCharOnShortArray",    JVM_ERR_VERIFY },
            { "equalsShortOnCharArray",    JVM_ERR_VERIFY },
            { "equalsLongOnIntArray",      JVM_ERR_VERIFY },
            { "equalsCharOnOneNullOneShort", JVM_ERR_VERIFY },
            { "fillCharOnShortArray",      JVM_ERR_VERIFY },
            { "fillShortOnCharArray",      JVM_ERR_VERIFY },
            { "fillLongOnIntArray",        JVM_ERR_VERIFY },
            { "fillLongWithObject",        JVM_ERR_VERIFY },
            { "parseLongWithObject",       JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w8_bad_ops) / sizeof(w8_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave8BadOps", w8_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave8BadOps.%s rejected with %d",
                     w8_bad_ops[i].name, (int)w8_bad_ops[i].want);
            CHECK(rc == w8_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for String.replace/toUpperCase/toLowerCase and Long.parseLong. */
        size_t w8_cap = 16384U;
        uint8_t *w8_buf = (uint8_t *)malloc(w8_cap);
        CHECK(w8_buf != NULL, "malloc w8 gc stress arena");
        if (w8_buf != NULL) {
            static jvm_vm_t w8vm;
            static jvm_class_t w8c;
            CHECK(jvm_vm_init(&w8vm, w8_buf, w8_cap, NULL) == JVM_OK, "w8vm init");
            CHECK(load_class(&w8vm, &w8c, g_class_Wave8Test, sizeof(g_class_Wave8Test)) == 0,
                  "w8vm load Wave8Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w8vm, "Wave8Test", "wave8GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave8GcStress(300) == 45150");
            CHECK(w8vm.gc_runs > 0U, "wave8GcStress triggered GC");
            CHECK(w8vm.bytes_allocated > w8_cap, "wave8GcStress allocated > arena size");

            (void)jvm_vm_gc(&w8vm);
            CHECK(w8vm.objs_used == 0U && w8vm.free_count == 0U &&
                  w8vm.bytes_reclaimed == w8vm.bytes_allocated,
                  "w8vm wave8GcStress reclaimed 100% of slots and payload bytes");
            free(w8_buf);
        }
    }

    /* ===== Wave 10: JVM_MAX_CLASSES=64, Arrays.equals/fill([Z), StringBuilder.delete/setLength, multianewarray [[C/[[S/[[J ===== */
    {
        static jvm_class_t c_w10, c_w10_bad;
        CHECK(JVM_MAX_CLASSES >= 64U, "JVM_MAX_CLASSES >= 64");
        CHECK(load_class(&vm, &c_w10, g_class_Wave10Test, sizeof(g_class_Wave10Test)) == 0, "load Wave10Test");
        CHECK(load_class(&vm, &c_w10_bad, g_class_Wave10BadOps, sizeof(g_class_Wave10BadOps)) == 0, "load Wave10BadOps");
        CHECK(vm.class_count > 32U, "host VM loaded >32 classes (verifies JVM_MAX_CLASSES=64)");

        rc = jvm_vm_invoke_static(&vm, "Wave10Test", "arraysBoolTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave10Test.arraysBoolTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave10Test", "arraysBoolErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave10Test.arraysBoolErrorsCaught() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave10Test", "stringBuilderDeleteTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave10Test.stringBuilderDeleteTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave10Test", "stringBuilderSetLengthTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave10Test.stringBuilderSetLengthTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave10Test", "stringBuilderW10ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 127,
              "Wave10Test.stringBuilderW10ErrorsCaught() == 127");
        rc = jvm_vm_invoke_static(&vm, "Wave10Test", "multiNewArrayExtraPrimTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave10Test.multiNewArrayExtraPrimTest() == 1");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w10_bad_ops[] = {
            { "equalsBoolOnByteArray",       JVM_ERR_VERIFY },
            { "equalsBoolOnOneNullOneByte",  JVM_ERR_VERIFY },
            { "fillBoolOnByteArray",         JVM_ERR_VERIFY },
            { "fillBoolWithObject",          JVM_ERR_VERIFY },
            { "sbDeleteWithObject",          JVM_ERR_VERIFY },
            { "sbSetLengthWithObject",       JVM_ERR_VERIFY },
            { "multiNewArrayDouble",         JVM_ERR_UNSUPPORTED_OP },
            { "multiNewArrayFloat",          JVM_ERR_UNSUPPORTED_OP },
        };
        for (size_t i = 0; i < sizeof(w10_bad_ops) / sizeof(w10_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave10BadOps", w10_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave10BadOps.%s rejected with %d",
                     w10_bad_ops[i].name, (int)w10_bad_ops[i].want);
            CHECK(rc == w10_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for StringBuilder.setLength/delete, boolean[], and [[C/[[S/[[J. */
        size_t w10_cap = 16384U;
        uint8_t *w10_buf = (uint8_t *)malloc(w10_cap);
        CHECK(w10_buf != NULL, "malloc w10 gc stress arena");
        if (w10_buf != NULL) {
            static jvm_vm_t w10vm;
            static jvm_class_t w10c;
            CHECK(jvm_vm_init(&w10vm, w10_buf, w10_cap, NULL) == JVM_OK, "w10vm init");
            CHECK(load_class(&w10vm, &w10c, g_class_Wave10Test, sizeof(g_class_Wave10Test)) == 0,
                  "w10vm load Wave10Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w10vm, "Wave10Test", "wave10GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave10GcStress(300) == 45150");
            CHECK(w10vm.gc_runs > 0U, "wave10GcStress triggered GC");
            CHECK(w10vm.bytes_allocated > w10_cap, "wave10GcStress allocated > arena size");

            (void)jvm_vm_gc(&w10vm);
            CHECK(w10vm.objs_used == 0U && w10vm.free_count == 0U &&
                  w10vm.bytes_reclaimed == w10vm.bytes_allocated,
                  "w10vm wave10GcStress reclaimed 100% of slots and payload bytes");
            free(w10_buf);
        }
    }

    /* ===== Wave 11: Arrays.copyOf([Z), OP_BASTORE & 1 masking, String.substring(I), StringBuilder.reverse/insert ===== */
    {
        static jvm_class_t c_w11, c_w11_bad;
        CHECK(load_class(&vm, &c_w11, g_class_Wave11Test, sizeof(g_class_Wave11Test)) == 0, "load Wave11Test");
        CHECK(load_class(&vm, &c_w11_bad, g_class_Wave11BadOps, sizeof(g_class_Wave11BadOps)) == 0, "load Wave11BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave11Test", "arraysCopyOfBoolTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave11Test.arraysCopyOfBoolTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave11Test", "boolBastoreMaskTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave11Test.boolBastoreMaskTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave11Test", "stringSubstring1ArgTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave11Test.stringSubstring1ArgTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave11Test", "stringBuilderReverseTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave11Test.stringBuilderReverseTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave11Test", "stringBuilderInsertTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave11Test.stringBuilderInsertTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave11Test", "wave11ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1023,
              "Wave11Test.wave11ErrorsCaught() == 1023");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w11_bad_ops[] = {
            { "copyOfBoolOnByteArray",    JVM_ERR_VERIFY },
            { "copyOfByteOnBoolArray",    JVM_ERR_VERIFY },
            { "copyOfBoolWithObjectLen",  JVM_ERR_VERIFY },
            { "substring1WithObject",     JVM_ERR_VERIFY },
            { "sbInsertWithObjectOffset", JVM_ERR_VERIFY },
            { "sbInsertWithNonStringObj", JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w11_bad_ops) / sizeof(w11_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave11BadOps", w11_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave11BadOps.%s rejected with %d",
                     w11_bad_ops[i].name, (int)w11_bad_ops[i].want);
            CHECK(rc == w11_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for boolean[] copyOf/bastore, substring(I), and StringBuilder.insert/reverse. */
        size_t w11_cap = 16384U;
        uint8_t *w11_buf = (uint8_t *)malloc(w11_cap);
        CHECK(w11_buf != NULL, "malloc w11 gc stress arena");
        if (w11_buf != NULL) {
            static jvm_vm_t w11vm;
            static jvm_class_t w11c;
            CHECK(jvm_vm_init(&w11vm, w11_buf, w11_cap, NULL) == JVM_OK, "w11vm init");
            CHECK(load_class(&w11vm, &w11c, g_class_Wave11Test, sizeof(g_class_Wave11Test)) == 0,
                  "w11vm load Wave11Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w11vm, "Wave11Test", "wave11GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave11GcStress(300) == 45150");
            CHECK(w11vm.gc_runs > 0U, "wave11GcStress triggered GC");
            CHECK(w11vm.bytes_allocated > w11_cap, "wave11GcStress allocated > arena size");

            (void)jvm_vm_gc(&w11vm);
            CHECK(w11vm.objs_used == 0U && w11vm.free_count == 0U &&
                  w11vm.bytes_reclaimed == w11vm.bytes_allocated,
                  "w11vm wave11GcStress reclaimed 100% of slots and payload bytes");
            free(w11_buf);
        }
    }

    /* ===== Wave 12: StringBuilder.insert(I/J/C), String.isEmpty/concat/lastIndexOf, Arrays.copyOfRange([I/[B) ===== */
    {
        static jvm_class_t c_w12, c_w12_bad;
        CHECK(load_class(&vm, &c_w12, g_class_Wave12Test, sizeof(g_class_Wave12Test)) == 0, "load Wave12Test");
        CHECK(load_class(&vm, &c_w12_bad, g_class_Wave12BadOps, sizeof(g_class_Wave12BadOps)) == 0, "load Wave12BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave12Test", "sbInsertIntTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave12Test.sbInsertIntTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave12Test", "sbInsertLongTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave12Test.sbInsertLongTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave12Test", "sbInsertCharTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave12Test.sbInsertCharTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave12Test", "stringIsEmptyConcatTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave12Test.stringIsEmptyConcatTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave12Test", "stringLastIndexOfTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave12Test.stringLastIndexOfTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave12Test", "arraysCopyOfRangeTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave12Test.arraysCopyOfRangeTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave12Test", "wave12ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1048575,
              "Wave12Test.wave12ErrorsCaught() == 1048575");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w12_bad_ops[] = {
            { "sbInsertIntWithObjOff",      JVM_ERR_VERIFY },
            { "sbInsertIntWithObjVal",      JVM_ERR_VERIFY },
            { "sbInsertLongWithIntVal",     JVM_ERR_VERIFY },
            { "sbInsertCharWithObjVal",     JVM_ERR_VERIFY },
            { "stringConcatWithNonString",  JVM_ERR_VERIFY },
            { "stringLastIndexOfWithObj",   JVM_ERR_VERIFY },
            { "copyOfRangeIntOnByteArray",  JVM_ERR_VERIFY },
            { "copyOfRangeByteOnBoolArray", JVM_ERR_VERIFY },
            { "copyOfRangeByteOnIntArray",  JVM_ERR_VERIFY },
            { "copyOfRangeIntWithObjFrom",  JVM_ERR_VERIFY },
            { "copyOfRangeIntWithObjTo",    JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w12_bad_ops) / sizeof(w12_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave12BadOps", w12_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave12BadOps.%s rejected with %d",
                     w12_bad_ops[i].name, (int)w12_bad_ops[i].want);
            CHECK(rc == w12_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for StringBuilder.insert(I/J/C), String.concat/isEmpty/lastIndexOf, Arrays.copyOfRange. */
        size_t w12_cap = 16384U;
        uint8_t *w12_buf = (uint8_t *)malloc(w12_cap);
        CHECK(w12_buf != NULL, "malloc w12 gc stress arena");
        if (w12_buf != NULL) {
            static jvm_vm_t w12vm;
            static jvm_class_t w12c;
            CHECK(jvm_vm_init(&w12vm, w12_buf, w12_cap, NULL) == JVM_OK, "w12vm init");
            CHECK(load_class(&w12vm, &w12c, g_class_Wave12Test, sizeof(g_class_Wave12Test)) == 0,
                  "w12vm load Wave12Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w12vm, "Wave12Test", "wave12GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave12GcStress(300) == 45150");
            CHECK(w12vm.gc_runs > 0U, "wave12GcStress triggered GC");
            CHECK(w12vm.bytes_allocated > w12_cap, "wave12GcStress allocated > arena size");

            (void)jvm_vm_gc(&w12vm);
            CHECK(w12vm.objs_used == 0U && w12vm.free_count == 0U &&
                  w12vm.bytes_reclaimed == w12vm.bytes_allocated,
                  "w12vm wave12GcStress reclaimed 100% of slots and payload bytes");
            free(w12_buf);
        }
    }

    /* ===== Wave 13: Arrays.copyOfRange([C/[S/[J/[Z/[Object;), String.indexOf(II)/lastIndexOf(String), StringBuilder.charAt(I) ===== */
    {
        static jvm_class_t c_w13, c_w13_bad;
        CHECK(load_class(&vm, &c_w13, g_class_Wave13Test, sizeof(g_class_Wave13Test)) == 0, "load Wave13Test");
        CHECK(load_class(&vm, &c_w13_bad, g_class_Wave13BadOps, sizeof(g_class_Wave13BadOps)) == 0, "load Wave13BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave13Test", "copyOfRangeCharShortLongTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave13Test.copyOfRangeCharShortLongTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave13Test", "copyOfRangeBoolRefTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave13Test.copyOfRangeBoolRefTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave13Test", "stringIndexOfFromTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave13Test.stringIndexOfFromTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave13Test", "stringLastIndexOfStrTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave13Test.stringLastIndexOfStrTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave13Test", "sbCharAtTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave13Test.sbCharAtTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave13Test", "wave13ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 8388607,
              "Wave13Test.wave13ErrorsCaught() == 8388607");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w13_bad_ops[] = {
            { "copyOfRangeCharOnShortArray",   JVM_ERR_VERIFY },
            { "copyOfRangeShortOnCharArray",   JVM_ERR_VERIFY },
            { "copyOfRangeLongOnIntArray",     JVM_ERR_VERIFY },
            { "copyOfRangeBoolOnByteArray",    JVM_ERR_VERIFY },
            { "copyOfRangeRefOnIntArray",      JVM_ERR_VERIFY },
            { "copyOfRangeRefOnString",        JVM_ERR_VERIFY },
            { "copyOfRangeCharWithObjFrom",    JVM_ERR_VERIFY },
            { "stringIndexOfFromWithObjCh",    JVM_ERR_VERIFY },
            { "stringIndexOfFromWithObjFrom",  JVM_ERR_VERIFY },
            { "stringLastIndexOfStrWithInt",   JVM_ERR_VERIFY },
            { "stringLastIndexOfStrWithNonStr",JVM_ERR_VERIFY },
            { "sbCharAtWithObjIdx",            JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w13_bad_ops) / sizeof(w13_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave13BadOps", w13_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave13BadOps.%s rejected with %d",
                     w13_bad_ops[i].name, (int)w13_bad_ops[i].want);
            CHECK(rc == w13_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for Arrays.copyOfRange([C/[S/[J/[Z/[Object;), String.indexOf/lastIndexOf, StringBuilder.charAt. */
        size_t w13_cap = 16384U;
        uint8_t *w13_buf = (uint8_t *)malloc(w13_cap);
        CHECK(w13_buf != NULL, "malloc w13 gc stress arena");
        if (w13_buf != NULL) {
            static jvm_vm_t w13vm;
            static jvm_class_t w13c;
            CHECK(jvm_vm_init(&w13vm, w13_buf, w13_cap, NULL) == JVM_OK, "w13vm init");
            CHECK(load_class(&w13vm, &w13c, g_class_Wave13Test, sizeof(g_class_Wave13Test)) == 0,
                  "w13vm load Wave13Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w13vm, "Wave13Test", "wave13GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave13GcStress(300) == 45150");
            CHECK(w13vm.gc_runs > 0U, "wave13GcStress triggered GC");
            CHECK(w13vm.bytes_allocated > w13_cap, "wave13GcStress allocated > arena size");

            (void)jvm_vm_gc(&w13vm);
            CHECK(w13vm.objs_used == 0U && w13vm.free_count == 0U &&
                  w13vm.bytes_reclaimed == w13vm.bytes_allocated,
                  "w13vm wave13GcStress reclaimed 100% of slots and payload bytes");
            free(w13_buf);
        }
    }

    /* ===== Wave 14: String.lastIndexOf(II)/indexOf(String,I), StringBuilder.setCharAt(IC)/substring(II), Arrays copyOf/copyOfRange refactor ===== */
    {
        static jvm_class_t c_w14, c_w14_bad;
        CHECK(load_class(&vm, &c_w14, g_class_Wave14Test, sizeof(g_class_Wave14Test)) == 0, "load Wave14Test");
        CHECK(load_class(&vm, &c_w14_bad, g_class_Wave14BadOps, sizeof(g_class_Wave14BadOps)) == 0, "load Wave14BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave14Test", "stringLastIndexOfFromTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave14Test.stringLastIndexOfFromTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave14Test", "stringIndexOfStrFromTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave14Test.stringIndexOfStrFromTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave14Test", "sbSetCharAtTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave14Test.sbSetCharAtTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave14Test", "sbSubstringTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave14Test.sbSubstringTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave14Test", "wave14ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 16383,
              "Wave14Test.wave14ErrorsCaught() == 16383");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w14_bad_ops[] = {
            { "stringLastIndexOfFromWithObjCh",   JVM_ERR_VERIFY },
            { "stringLastIndexOfFromWithObjFrom", JVM_ERR_VERIFY },
            { "stringIndexOfStrFromWithIntStr",   JVM_ERR_VERIFY },
            { "stringIndexOfStrFromWithNonStr",   JVM_ERR_VERIFY },
            { "stringIndexOfStrFromWithObjFrom",  JVM_ERR_VERIFY },
            { "sbSetCharAtWithObjIdx",            JVM_ERR_VERIFY },
            { "sbSetCharAtWithObjChar",           JVM_ERR_VERIFY },
            { "sbSubstringWithObjStart",          JVM_ERR_VERIFY },
            { "sbSubstringWithObjEnd",            JVM_ERR_VERIFY },
            { "copyOfIntOnLongArray",             JVM_ERR_VERIFY },
            { "copyOfBoolOnByteArray",            JVM_ERR_VERIFY },
            { "copyOfRangeRefOnCharArray",        JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w14_bad_ops) / sizeof(w14_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave14BadOps", w14_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave14BadOps.%s rejected with %d",
                     w14_bad_ops[i].name, (int)w14_bad_ops[i].want);
            CHECK(rc == w14_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for StringBuilder.setCharAt/substring, String.indexOf/lastIndexOf, Arrays copyOf/copyOfRange. */
        size_t w14_cap = 16384U;
        uint8_t *w14_buf = (uint8_t *)malloc(w14_cap);
        CHECK(w14_buf != NULL, "malloc w14 gc stress arena");
        if (w14_buf != NULL) {
            static jvm_vm_t w14vm;
            static jvm_class_t w14c;
            CHECK(jvm_vm_init(&w14vm, w14_buf, w14_cap, NULL) == JVM_OK, "w14vm init");
            CHECK(load_class(&w14vm, &w14c, g_class_Wave14Test, sizeof(g_class_Wave14Test)) == 0,
                  "w14vm load Wave14Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w14vm, "Wave14Test", "wave14GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave14GcStress(300) == 45150");
            CHECK(w14vm.gc_runs > 0U, "wave14GcStress triggered GC");
            CHECK(w14vm.bytes_allocated > w14_cap, "wave14GcStress allocated > arena size");

            (void)jvm_vm_gc(&w14vm);
            CHECK(w14vm.objs_used == 0U && w14vm.free_count == 0U &&
                  w14vm.bytes_reclaimed == w14vm.bytes_allocated,
                  "w14vm wave14GcStress reclaimed 100% of slots and payload bytes");
            free(w14_buf);
        }
    }

    /* ===== Wave 15: String.lastIndexOf(String,I)/contains(CharSequence), StringBuilder.insert(IZ)/substring(I) ===== */
    {
        static jvm_class_t c_dummy_cs, c_w15, c_w15_bad;
        CHECK(load_class(&vm, &c_dummy_cs, g_class_DummyCharSeq, sizeof(g_class_DummyCharSeq)) == 0,
              "load DummyCharSeq");
        CHECK(load_class(&vm, &c_w15, g_class_Wave15Test, sizeof(g_class_Wave15Test)) == 0,
              "load Wave15Test");
        CHECK(load_class(&vm, &c_w15_bad, g_class_Wave15BadOps, sizeof(g_class_Wave15BadOps)) == 0,
              "load Wave15BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave15Test", "stringLastIndexOfStrFromTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave15Test.stringLastIndexOfStrFromTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave15Test", "stringContainsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave15Test.stringContainsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave15Test", "sbInsertBoolTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave15Test.sbInsertBoolTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave15Test", "sbSubstring1Test", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave15Test.sbSubstring1Test() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave15Test", "wave15ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 8191,
              "Wave15Test.wave15ErrorsCaught() == 8191");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w15_bad_ops[] = {
            { "stringLastIndexOfStrFromWithIntStr",   JVM_ERR_VERIFY },
            { "stringLastIndexOfStrFromWithNonStr",   JVM_ERR_VERIFY },
            { "stringLastIndexOfStrFromWithObjFrom",  JVM_ERR_VERIFY },
            { "stringContainsWithIntArg",             JVM_ERR_VERIFY },
            { "stringContainsWithObjectArg",          JVM_ERR_VERIFY },
            { "stringContainsWithUnsupportedCharSeq", JVM_ERR_UNSUPPORTED_OP },
            { "sbInsertBoolWithObjOffset",            JVM_ERR_VERIFY },
            { "sbInsertBoolWithObjBool",              JVM_ERR_VERIFY },
            { "sbSubstring1WithObjStart",             JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w15_bad_ops) / sizeof(w15_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave15BadOps", w15_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave15BadOps.%s rejected with %d",
                     w15_bad_ops[i].name, (int)w15_bad_ops[i].want);
            CHECK(rc == w15_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for String.lastIndexOf(String,I)/contains(CharSequence), StringBuilder.insert(IZ)/substring(I). */
        size_t w15_cap = 16384U;
        uint8_t *w15_buf = (uint8_t *)malloc(w15_cap);
        CHECK(w15_buf != NULL, "malloc w15 gc stress arena");
        if (w15_buf != NULL) {
            static jvm_vm_t w15vm;
            static jvm_class_t w15c;
            CHECK(jvm_vm_init(&w15vm, w15_buf, w15_cap, NULL) == JVM_OK, "w15vm init");
            CHECK(load_class(&w15vm, &w15c, g_class_Wave15Test, sizeof(g_class_Wave15Test)) == 0,
                  "w15vm load Wave15Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w15vm, "Wave15Test", "wave15GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave15GcStress(300) == 45150");
            CHECK(w15vm.gc_runs > 0U, "wave15GcStress triggered GC");
            CHECK(w15vm.bytes_allocated > w15_cap, "wave15GcStress allocated > arena size");

            (void)jvm_vm_gc(&w15vm);
            CHECK(w15vm.objs_used == 0U && w15vm.free_count == 0U &&
                  w15vm.bytes_reclaimed == w15vm.bytes_allocated,
                  "w15vm wave15GcStress reclaimed 100% of slots and payload bytes");
            free(w15_buf);
        }
    }

    /* ===== Wave 16: StringBuilder.append(Z), String.valueOf(Z/C), String.equalsIgnoreCase(String) ===== */
    {
        static jvm_class_t c_w16, c_w16_bad;
        CHECK(load_class(&vm, &c_w16, g_class_Wave16Test, sizeof(g_class_Wave16Test)) == 0,
              "load Wave16Test");
        CHECK(load_class(&vm, &c_w16_bad, g_class_Wave16BadOps, sizeof(g_class_Wave16BadOps)) == 0,
              "load Wave16BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave16Test", "sbAppendBoolTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave16Test.sbAppendBoolTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave16Test", "stringValueOfBoolTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave16Test.stringValueOfBoolTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave16Test", "stringEqualsIgnoreCaseTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave16Test.stringEqualsIgnoreCaseTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave16Test", "stringValueOfCharTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave16Test.stringValueOfCharTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave16Test", "wave16ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 3,
              "Wave16Test.wave16ErrorsCaught() == 3");

        rc = jvm_vm_invoke_static(&vm, "Wave16Test", "nullCharString", "()Ljava/lang/String;", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_REF && ret.v.ref != 0U &&
              ret.v.ref <= JVM_MAX_OBJECTS &&
              vm.objs[ret.v.ref - 1U].kind == JVM_OBJ_STRING &&
              vm.objs[ret.v.ref - 1U].count == 2U &&
              vm.objs[ret.v.ref - 1U].data.bytes != NULL &&
              vm.objs[ret.v.ref - 1U].data.bytes[0] == 0xC0U &&
              vm.objs[ret.v.ref - 1U].data.bytes[1] == 0x80U,
              "String.valueOf('\\u0000') encodes raw MUTF-8 0xC0 0x80");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w16_bad_ops[] = {
            { "sbAppendBoolWithObjArg",           JVM_ERR_VERIFY },
            { "stringValueOfBoolWithObjArg",      JVM_ERR_VERIFY },
            { "stringValueOfCharWithObjArg",      JVM_ERR_VERIFY },
            { "stringEqualsIgnoreCaseWithIntArg", JVM_ERR_VERIFY },
            { "stringEqualsIgnoreCaseWithNonStr", JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w16_bad_ops) / sizeof(w16_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave16BadOps", w16_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave16BadOps.%s rejected with %d",
                     w16_bad_ops[i].name, (int)w16_bad_ops[i].want);
            CHECK(rc == w16_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for StringBuilder.append(Z), String.valueOf(Z/C), equalsIgnoreCase. */
        size_t w16_cap = 16384U;
        uint8_t *w16_buf = (uint8_t *)malloc(w16_cap);
        CHECK(w16_buf != NULL, "malloc w16 gc stress arena");
        if (w16_buf != NULL) {
            static jvm_vm_t w16vm;
            static jvm_class_t w16c;
            CHECK(jvm_vm_init(&w16vm, w16_buf, w16_cap, NULL) == JVM_OK, "w16vm init");
            CHECK(load_class(&w16vm, &w16c, g_class_Wave16Test, sizeof(g_class_Wave16Test)) == 0,
                  "w16vm load Wave16Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w16vm, "Wave16Test", "wave16GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave16GcStress(300) == 45150");
            CHECK(w16vm.gc_runs > 0U, "wave16GcStress triggered GC");
            CHECK(w16vm.bytes_allocated > w16_cap, "wave16GcStress allocated > arena size");

            (void)jvm_vm_gc(&w16vm);
            CHECK(w16vm.objs_used == 0U && w16vm.free_count == 0U &&
                  w16vm.bytes_reclaimed == w16vm.bytes_allocated,
                  "w16vm wave16GcStress reclaimed 100% of slots and payload bytes");
            free(w16_buf);
        }
    }

    /* ===== Wave 17: StringBuilder.append(CharSequence), String.startsWith(String,I), String.regionMatches(I,String,I,I) ===== */
    {
        static jvm_class_t c_w17, c_w17_bad;
        CHECK(load_class(&vm, &c_w17, g_class_Wave17Test, sizeof(g_class_Wave17Test)) == 0,
              "load Wave17Test");
        CHECK(load_class(&vm, &c_w17_bad, g_class_Wave17BadOps, sizeof(g_class_Wave17BadOps)) == 0,
              "load Wave17BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave17Test", "sbAppendCharSeqTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave17Test.sbAppendCharSeqTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave17Test", "stringStartsWithOffsetTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave17Test.stringStartsWithOffsetTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave17Test", "stringRegionMatchesTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave17Test.stringRegionMatchesTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave17Test", "wave17ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 31,
              "Wave17Test.wave17ErrorsCaught() == 31");
        rc = jvm_vm_invoke_static(&vm, "Wave17Test", "sbAppendDummyCharSeq", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNSUPPORTED_OP,
              "Wave17Test.sbAppendDummyCharSeq() returns JVM_ERR_UNSUPPORTED_OP");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w17_bad_ops[] = {
            { "sbAppendCsWithIntArg",          JVM_ERR_VERIFY },
            { "sbAppendCsWithNonCsObj",        JVM_ERR_VERIFY },
            { "stringStartsWithOffWithNonStr", JVM_ERR_VERIFY },
            { "stringStartsWithOffWithObjOff", JVM_ERR_VERIFY },
            { "stringRegionMatchesWithNonStr", JVM_ERR_VERIFY },
            { "stringRegionMatchesWithObjLen", JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w17_bad_ops) / sizeof(w17_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave17BadOps", w17_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave17BadOps.%s rejected with %d",
                     w17_bad_ops[i].name, (int)w17_bad_ops[i].want);
            CHECK(rc == w17_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for StringBuilder.append(CharSequence) incl. self-alias, startsWith(S,I), regionMatches. */
        size_t w17_cap = 16384U;
        uint8_t *w17_buf = (uint8_t *)malloc(w17_cap);
        CHECK(w17_buf != NULL, "malloc w17 gc stress arena");
        if (w17_buf != NULL) {
            static jvm_vm_t w17vm;
            static jvm_class_t w17c;
            CHECK(jvm_vm_init(&w17vm, w17_buf, w17_cap, NULL) == JVM_OK, "w17vm init");
            CHECK(load_class(&w17vm, &w17c, g_class_Wave17Test, sizeof(g_class_Wave17Test)) == 0,
                  "w17vm load Wave17Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w17vm, "Wave17Test", "wave17GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave17GcStress(300) == 45150");
            CHECK(w17vm.gc_runs > 0U, "wave17GcStress triggered GC");
            CHECK(w17vm.bytes_allocated > w17_cap, "wave17GcStress allocated > arena size");

            (void)jvm_vm_gc(&w17vm);
            CHECK(w17vm.objs_used == 0U && w17vm.free_count == 0U &&
                  w17vm.bytes_reclaimed == w17vm.bytes_allocated,
                  "w17vm wave17GcStress reclaimed 100% of slots and payload bytes");
            free(w17_buf);
        }
    }

    /* ===== Wave 18: String.regionMatches(Z,I,String,I,I) & StringBuilder.append(CharSequence,I,I) ===== */
    {
        static jvm_class_t c_w18, c_w18_bad;
        CHECK(load_class(&vm, &c_w18, g_class_Wave18Test, sizeof(g_class_Wave18Test)) == 0,
              "load Wave18Test");
        CHECK(load_class(&vm, &c_w18_bad, g_class_Wave18BadOps, sizeof(g_class_Wave18BadOps)) == 0,
              "load Wave18BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave18Test", "stringRegionMatchesIgnoreCaseTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave18Test.stringRegionMatchesIgnoreCaseTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave18Test", "sbAppendCharSeqRangeTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave18Test.sbAppendCharSeqRangeTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave18Test", "wave18ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1023,
              "Wave18Test.wave18ErrorsCaught() == 1023");
        rc = jvm_vm_invoke_static(&vm, "Wave18Test", "sbAppendDummyCharSeqRange", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNSUPPORTED_OP,
              "Wave18Test.sbAppendDummyCharSeqRange() returns JVM_ERR_UNSUPPORTED_OP");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w18_bad_ops[] = {
            { "regionMatchesIcWithObjFlag",  JVM_ERR_VERIFY },
            { "regionMatchesIcWithNonStr",   JVM_ERR_VERIFY },
            { "regionMatchesIcWithObjLen",   JVM_ERR_VERIFY },
            { "sbAppendCsRangeWithIntCs",    JVM_ERR_VERIFY },
            { "sbAppendCsRangeWithNonCsObj", JVM_ERR_VERIFY },
            { "sbAppendCsRangeWithObjStart", JVM_ERR_VERIFY },
            { "sbAppendCsRangeWithObjEnd",   JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w18_bad_ops) / sizeof(w18_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave18BadOps", w18_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave18BadOps.%s rejected with %d",
                     w18_bad_ops[i].name, (int)w18_bad_ops[i].want);
            CHECK(rc == w18_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for regionMatches(Z,I,String,I,I) & StringBuilder.append(CharSequence,I,I). */
        size_t w18_cap = 16384U;
        uint8_t *w18_buf = (uint8_t *)malloc(w18_cap);
        CHECK(w18_buf != NULL, "malloc w18 gc stress arena");
        if (w18_buf != NULL) {
            static jvm_vm_t w18vm;
            static jvm_class_t w18c;
            CHECK(jvm_vm_init(&w18vm, w18_buf, w18_cap, NULL) == JVM_OK, "w18vm init");
            CHECK(load_class(&w18vm, &w18c, g_class_Wave18Test, sizeof(g_class_Wave18Test)) == 0,
                  "w18vm load Wave18Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w18vm, "Wave18Test", "wave18GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave18GcStress(300) == 45150");
            CHECK(w18vm.gc_runs > 0U, "wave18GcStress triggered GC");
            CHECK(w18vm.bytes_allocated > w18_cap, "wave18GcStress allocated > arena size");

            (void)jvm_vm_gc(&w18vm);
            CHECK(w18vm.objs_used == 0U && w18vm.free_count == 0U &&
                  w18vm.bytes_reclaimed == w18vm.bytes_allocated,
                  "w18vm wave18GcStress reclaimed 100% of slots and payload bytes");
            free(w18_buf);
        }
    }

    /* ===== Wave 19: StringBuilder.replace, StringBuilder.insert(CharSequence,I,I), String.contentEquals ===== */
    {
        static jvm_class_t c_w19, c_w19_bad;
        CHECK(load_class(&vm, &c_w19, g_class_Wave19Test, sizeof(g_class_Wave19Test)) == 0,
              "load Wave19Test");
        CHECK(load_class(&vm, &c_w19_bad, g_class_Wave19BadOps, sizeof(g_class_Wave19BadOps)) == 0,
              "load Wave19BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave19Test", "sbReplaceTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave19Test.sbReplaceTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave19Test", "sbInsertCharSeqRangeTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave19Test.sbInsertCharSeqRangeTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave19Test", "stringContentEqualsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave19Test.stringContentEqualsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave19Test", "wave19ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 4095,
              "Wave19Test.wave19ErrorsCaught() == 4095");
        rc = jvm_vm_invoke_static(&vm, "Wave19Test", "sbInsertDummyCharSeqRange", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNSUPPORTED_OP,
              "Wave19Test.sbInsertDummyCharSeqRange() returns JVM_ERR_UNSUPPORTED_OP");
        rc = jvm_vm_invoke_static(&vm, "Wave19Test", "stringContentEqualsDummyCharSeq", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNSUPPORTED_OP,
              "Wave19Test.stringContentEqualsDummyCharSeq() returns JVM_ERR_UNSUPPORTED_OP");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w19_bad_ops[] = {
            { "sbReplaceWithObjStart",       JVM_ERR_VERIFY },
            { "sbReplaceWithObjEnd",         JVM_ERR_VERIFY },
            { "sbReplaceWithNonStr",         JVM_ERR_VERIFY },
            { "sbInsertCsRangeWithObjOff",   JVM_ERR_VERIFY },
            { "sbInsertCsRangeWithIntCs",    JVM_ERR_VERIFY },
            { "sbInsertCsRangeWithNonCsObj", JVM_ERR_VERIFY },
            { "sbInsertCsRangeWithObjStart", JVM_ERR_VERIFY },
            { "sbInsertCsRangeWithObjEnd",   JVM_ERR_VERIFY },
            { "strContentEqualsWithIntCs",   JVM_ERR_VERIFY },
            { "strContentEqualsWithNonCsObj", JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w19_bad_ops) / sizeof(w19_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave19BadOps", w19_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave19BadOps.%s rejected with %d",
                     w19_bad_ops[i].name, (int)w19_bad_ops[i].want);
            CHECK(rc == w19_bad_ops[i].want, msg);
        }

        /* Tight-arena GC stress for replace, self-aliasing insert(CharSequence,I,I), contentEquals. */
        size_t w19_cap = 16384U;
        uint8_t *w19_buf = (uint8_t *)malloc(w19_cap);
        CHECK(w19_buf != NULL, "malloc w19 gc stress arena");
        if (w19_buf != NULL) {
            static jvm_vm_t w19vm;
            static jvm_class_t w19c;
            CHECK(jvm_vm_init(&w19vm, w19_buf, w19_cap, NULL) == JVM_OK, "w19vm init");
            CHECK(load_class(&w19vm, &w19c, g_class_Wave19Test, sizeof(g_class_Wave19Test)) == 0,
                  "w19vm load Wave19Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 300;
            rc = jvm_vm_invoke_static(&w19vm, "Wave19Test", "wave19GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 45150,
                  "wave19GcStress(300) == 45150");
            CHECK(w19vm.gc_runs > 0U, "wave19GcStress triggered GC");
            CHECK(w19vm.bytes_allocated > w19_cap, "wave19GcStress allocated > arena size");

            (void)jvm_vm_gc(&w19vm);
            CHECK(w19vm.objs_used == 0U && w19vm.free_count == 0U &&
                  w19vm.bytes_reclaimed == w19vm.bytes_allocated,
                  "w19vm wave19GcStress reclaimed 100% of slots and payload bytes");
            free(w19_buf);
        }
    }

    /* ===== Wave 20: StringBuilder.<init>(String), <init>(I), capacity(), ensureCapacity(I) ===== */
    {
        static jvm_class_t c_w20, c_w20_bad;
        CHECK(load_class(&vm, &c_w20, g_class_Wave20Test, sizeof(g_class_Wave20Test)) == 0,
              "load Wave20Test");
        CHECK(load_class(&vm, &c_w20_bad, g_class_Wave20BadOps, sizeof(g_class_Wave20BadOps)) == 0,
              "load Wave20BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave20Test", "sbInitStringTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave20Test.sbInitStringTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave20Test", "sbInitCapTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave20Test.sbInitCapTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave20Test", "sbCapacityEnsureTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave20Test.sbCapacityEnsureTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave20Test", "wave20ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 255,
              "Wave20Test.wave20ErrorsCaught() == 255");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w20_bad_ops[] = {
            { "sbInitCapWithObj",      JVM_ERR_VERIFY },
            { "sbInitCapOnNonSb",      JVM_ERR_VERIFY },
            { "sbInitCapOnNull",       JVM_ERR_UNCAUGHT_EX },
            { "sbInitStrWithInt",      JVM_ERR_VERIFY },
            { "sbInitStrWithNonStrObj", JVM_ERR_VERIFY },
            { "sbInitStrOnNonSb",      JVM_ERR_VERIFY },
            { "sbInitStrOnNull",       JVM_ERR_UNCAUGHT_EX },
            { "sbEnsureCapWithObj",    JVM_ERR_VERIFY },
        };
        for (size_t i = 0; i < sizeof(w20_bad_ops) / sizeof(w20_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave20BadOps", w20_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave20BadOps.%s rejected with %d",
                     w20_bad_ops[i].name, (int)w20_bad_ops[i].want);
            CHECK(rc == w20_bad_ops[i].want, msg);
            if (w20_bad_ops[i].want == JVM_ERR_UNCAUGHT_EX) {
                snprintf(msg, sizeof(msg), "Wave20BadOps.%s threw NullPointerException",
                         w20_bad_ops[i].name);
                CHECK(strcmp(vm.last_exception, "java/lang/NullPointerException") == 0, msg);
            }
        }

        /* Tight-arena GC stress for <init>(String), <init>(I), capacity(), ensureCapacity(I). */
        size_t w20_cap = 16384U;
        uint8_t *w20_buf = (uint8_t *)malloc(w20_cap);
        CHECK(w20_buf != NULL, "malloc w20 gc stress arena");
        if (w20_buf != NULL) {
            static jvm_vm_t w20vm;
            static jvm_class_t w20c;
            CHECK(jvm_vm_init(&w20vm, w20_buf, w20_cap, NULL) == JVM_OK, "w20vm init");
            CHECK(load_class(&w20vm, &w20c, g_class_Wave20Test, sizeof(g_class_Wave20Test)) == 0,
                  "w20vm load Wave20Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 200;
            rc = jvm_vm_invoke_static(&w20vm, "Wave20Test", "wave20GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 20100,
                  "wave20GcStress(200) == 20100");
            CHECK(w20vm.gc_runs > 0U, "wave20GcStress triggered GC");
            CHECK(w20vm.bytes_allocated > w20_cap, "wave20GcStress allocated > arena size");

            (void)jvm_vm_gc(&w20vm);
            CHECK(w20vm.objs_used == 0U && w20vm.free_count == 0U &&
                  w20vm.bytes_reclaimed == w20vm.bytes_allocated,
                  "w20vm wave20GcStress reclaimed 100% of slots and payload bytes");
            free(w20_buf);
        }
    }

    /* ===== Wave 21: StringBuilder.<init>(CharSequence), trimToSize(), String.valueOf([C/[CII), toCharArray() ===== */
    {
        static jvm_class_t c_w21, c_w21_bad;
        CHECK(load_class(&vm, &c_w21, g_class_Wave21Test, sizeof(g_class_Wave21Test)) == 0,
              "load Wave21Test");
        CHECK(load_class(&vm, &c_w21_bad, g_class_Wave21BadOps, sizeof(g_class_Wave21BadOps)) == 0,
              "load Wave21BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave21Test", "sbInitCharSeqTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave21Test.sbInitCharSeqTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave21Test", "sbTrimToSizeTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave21Test.sbTrimToSizeTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave21Test", "stringCharArrayTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave21Test.stringCharArrayTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave21Test", "wave21ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 2047,
              "Wave21Test.wave21ErrorsCaught() == 2047");

        /* Direct raw-byte check: \u0000 must encode as MUTF-8 0xC0 0x80. */
        rc = jvm_vm_invoke_static(&vm, "Wave21Test", "makeNulString", "()Ljava/lang/String;", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_REF && ret.v.ref != 0U && ret.v.ref <= JVM_MAX_OBJECTS,
              "Wave21Test.makeNulString() returned valid String ref");
        if (rc == JVM_OK && ret.kind == JVM_VAL_REF && ret.v.ref != 0U && ret.v.ref <= JVM_MAX_OBJECTS) {
            const jvm_obj_t *sobj = &vm.objs[ret.v.ref - 1U];
            static const uint8_t want_mutf8[4] = { 'a', 0xC0U, 0x80U, 'b' };
            CHECK(sobj->kind == JVM_OBJ_STRING && sobj->count == 4U &&
                  sobj->data.bytes != NULL &&
                  jvm_memcmp(sobj->data.bytes, want_mutf8, 4U) == 0,
                  "String.valueOf([C) encodes U+0000 as MUTF-8 0xC0 0x80");
        }

        static const struct {
            const char *name;
            jvm_status_t want;
        } w21_bad_ops[] = {
            { "sbInitCsWithInt",              JVM_ERR_VERIFY },
            { "sbInitCsWithNonCsObj",         JVM_ERR_VERIFY },
            { "sbInitCsOnNonSb",              JVM_ERR_VERIFY },
            { "sbInitCsOnNull",               JVM_ERR_UNCAUGHT_EX },
            { "sbInitCsUnsupported",          JVM_ERR_UNSUPPORTED_OP },
            { "strValOfCharArrWithInt",       JVM_ERR_VERIFY },
            { "strValOfCharArrWithByteArr",   JVM_ERR_VERIFY },
            { "strValOfCharArrRangeWithObj",  JVM_ERR_VERIFY },
            { "strValOfCharArrRangeWithByteArr", JVM_ERR_VERIFY },
            { "strToCharArrOnNonStr",         JVM_ERR_NOT_FOUND },
        };
        for (size_t i = 0; i < sizeof(w21_bad_ops) / sizeof(w21_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave21BadOps", w21_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave21BadOps.%s rejected with %d",
                     w21_bad_ops[i].name, (int)w21_bad_ops[i].want);
            CHECK(rc == w21_bad_ops[i].want, msg);
            if (w21_bad_ops[i].want == JVM_ERR_UNCAUGHT_EX) {
                snprintf(msg, sizeof(msg), "Wave21BadOps.%s threw NullPointerException",
                         w21_bad_ops[i].name);
                CHECK(strcmp(vm.last_exception, "java/lang/NullPointerException") == 0, msg);
            }
        }

        /* Direct trimToSize() payload reclamation check + tight-arena GC stress. */
        size_t w21_cap = 16384U;
        uint8_t *w21_buf = (uint8_t *)malloc(w21_cap);
        CHECK(w21_buf != NULL, "malloc w21 gc stress arena");
        if (w21_buf != NULL) {
            static jvm_vm_t w21vm;
            static jvm_class_t w21c;
            CHECK(jvm_vm_init(&w21vm, w21_buf, w21_cap, NULL) == JVM_OK, "w21vm init");
            CHECK(load_class(&w21vm, &w21c, g_class_Wave21Test, sizeof(g_class_Wave21Test)) == 0,
                  "w21vm load Wave21Test");

            size_t used_before = w21vm.arena.used;
            rc = jvm_vm_invoke_static(&w21vm, "Wave21Test", "sbTrimReclaimCheck", "()I", NULL, 0, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 8,
                  "Wave21Test.sbTrimReclaimCheck() == 8");
            CHECK(w21vm.gc_runs == 0U && w21vm.bytes_allocated == 520U &&
                  w21vm.bytes_reclaimed == 504U && w21vm.free_count == 0U &&
                  w21vm.arena.used == used_before + 16U,
                  "trimToSize reclaimed 504 unused payload bytes and rolled back arena tail");

            (void)jvm_vm_gc(&w21vm);
            CHECK(w21vm.objs_used == 0U && w21vm.free_count == 0U &&
                  w21vm.bytes_reclaimed == w21vm.bytes_allocated &&
                  w21vm.arena.used == used_before,
                  "w21vm reclaimed remaining 16 bytes after GC");

            /* Mid-arena trimToSize puts unused tail into free_list and GC coalesces 100%. */
            uint64_t alloc_before = w21vm.bytes_allocated;
            uint64_t recl_before = w21vm.bytes_reclaimed;
            rc = jvm_vm_invoke_static(&w21vm, "Wave21Test", "sbTrimMidArenaCheck", "()I", NULL, 0, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 8,
                  "Wave21Test.sbTrimMidArenaCheck() == 8");
            CHECK(w21vm.gc_runs == 1U &&
                  w21vm.bytes_allocated - alloc_before == 520U &&
                  w21vm.bytes_reclaimed - recl_before == 504U &&
                  w21vm.free_count == 1U,
                  "trimToSize mid-arena freed 504 bytes into free_list");

            (void)jvm_vm_gc(&w21vm);
            CHECK(w21vm.objs_used == 0U && w21vm.free_count == 0U &&
                  w21vm.bytes_reclaimed == w21vm.bytes_allocated &&
                  w21vm.arena.used == used_before,
                  "w21vm mid-arena coalesced 100% after GC");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 200;
            rc = jvm_vm_invoke_static(&w21vm, "Wave21Test", "wave21GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 20100,
                  "wave21GcStress(200) == 20100");
            CHECK(w21vm.gc_runs > 0U, "wave21GcStress triggered GC");
            CHECK(w21vm.bytes_allocated > w21_cap, "wave21GcStress allocated > arena size");

            (void)jvm_vm_gc(&w21vm);
            CHECK(w21vm.objs_used == 0U && w21vm.free_count == 0U &&
                  w21vm.bytes_reclaimed == w21vm.bytes_allocated,
                  "w21vm wave21GcStress reclaimed 100% of slots and payload bytes");
            free(w21_buf);
        }
    }

    /* Wave 22: java/lang/Character classification, case conversion, and radix digit helpers. */
    {
        static jvm_class_t c_w22, c_w22_bad;
        CHECK(load_class(&vm, &c_w22, g_class_Wave22Test, sizeof(g_class_Wave22Test)) == 0,
              "load Wave22Test");
        CHECK(load_class(&vm, &c_w22_bad, g_class_Wave22BadOps, sizeof(g_class_Wave22BadOps)) == 0,
              "load Wave22BadOps");

        rc = jvm_vm_invoke_static(&vm, "Wave22Test", "charClassTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave22Test.charClassTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave22Test", "charCaseTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave22Test.charCaseTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave22Test", "charDigitTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave22Test.charDigitTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave22Test", "charRoundTripTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave22Test.charRoundTripTest() == 1");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w22_bad_ops[] = {
            { "isDigitWithObj",    JVM_ERR_VERIFY },
            { "isDigitWithLong",   JVM_ERR_VERIFY },
            { "toUpperWithObj",    JVM_ERR_VERIFY },
            { "digitWithObjRadix", JVM_ERR_VERIFY },
            { "digitWithObjChar",  JVM_ERR_VERIFY },
            { "forDigitWithLong",  JVM_ERR_VERIFY },
            { "unknownCharMethod", JVM_ERR_NOT_FOUND },
        };
        for (size_t i = 0; i < sizeof(w22_bad_ops) / sizeof(w22_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave22BadOps", w22_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave22BadOps.%s rejected with %d",
                     w22_bad_ops[i].name, (int)w22_bad_ops[i].want);
            CHECK(rc == w22_bad_ops[i].want, msg);
        }
    }

    /* Wave 23: StringBuilder.append([C), append([CII), insert(I[C), String.getChars(II[CI)V. */
    {
        static jvm_class_t c_w23, c_w23_bad;
        CHECK(load_class(&vm, &c_w23, g_class_Wave23Test, sizeof(g_class_Wave23Test)) == 0,
              "load Wave23Test");
        CHECK(load_class(&vm, &c_w23_bad, g_class_Wave23BadOps, sizeof(g_class_Wave23BadOps)) == 0,
              "load Wave23BadOps");
        CHECK(vm.class_count == 60U, "host VM loaded 60/64 classes");

        rc = jvm_vm_invoke_static(&vm, "Wave23Test", "sbAppendCharsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave23Test.sbAppendCharsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave23Test", "sbAppendCharsRangeTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave23Test.sbAppendCharsRangeTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave23Test", "sbInsertCharsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave23Test.sbInsertCharsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave23Test", "stringGetCharsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave23Test.stringGetCharsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave23Test", "wave23ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1048575,
              "Wave23Test.wave23ErrorsCaught() == 1048575 (bits 0..19)");

        static const char *const w23_bad_ops[] = {
            "appendCharsWithByteArr",
            "appendCharsWithString",
            "appendCharsRangeWithByteArr",
            "appendCharsRangeWithObjOff",
            "appendCharsRangeWithLongLen",
            "insertCharsWithByteArr",
            "insertCharsWithObjOff",
            "getCharsWithByteArr",
            "getCharsWithObjDstBegin",
            "getCharsWithLongSrcBegin",
        };
        for (size_t i = 0; i < sizeof(w23_bad_ops) / sizeof(w23_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave23BadOps", w23_bad_ops[i], "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave23BadOps.%s rejected with JVM_ERR_VERIFY",
                     w23_bad_ops[i]);
            CHECK(rc == JVM_ERR_VERIFY, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W23");

        /* Tight-arena GC stress keeping char[] and StringBuilder live across growth & compaction. */
        size_t w23_cap = 16384U;
        uint8_t *w23_buf = (uint8_t *)malloc(w23_cap);
        CHECK(w23_buf != NULL, "malloc w23 gc stress arena");
        if (w23_buf != NULL) {
            static jvm_vm_t w23vm;
            static jvm_class_t w23c;
            CHECK(jvm_vm_init(&w23vm, w23_buf, w23_cap, NULL) == JVM_OK, "w23vm init");
            CHECK(load_class(&w23vm, &w23c, g_class_Wave23Test, sizeof(g_class_Wave23Test)) == 0,
                  "w23vm load Wave23Test");

            args[0].kind = JVM_VAL_INT;
            args[0].v.i = 200;
            rc = jvm_vm_invoke_static(&w23vm, "Wave23Test", "wave23GcStress", "(I)I", args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 20100,
                  "wave23GcStress(200) == 20100");
            CHECK(w23vm.gc_runs > 0U, "wave23GcStress triggered GC");
            CHECK(w23vm.bytes_allocated > w23_cap, "wave23GcStress allocated > arena size");

            (void)jvm_vm_gc(&w23vm);
            CHECK(w23vm.objs_used == 0U && w23vm.free_count == 0U &&
                  w23vm.bytes_reclaimed == w23vm.bytes_allocated,
                  "w23vm wave23GcStress reclaimed 100% of slots and payload bytes");
            free(w23_buf);
        }
    }

    /* Wave 24: java/lang/Math int/long helpers & Integer/Long bit utilities. */
    {
        static jvm_class_t c_w24, c_w24_bad;
        CHECK(load_class(&vm, &c_w24, g_class_Wave24Test, sizeof(g_class_Wave24Test)) == 0,
              "load Wave24Test");
        CHECK(load_class(&vm, &c_w24_bad, g_class_Wave24BadOps, sizeof(g_class_Wave24BadOps)) == 0,
              "load Wave24BadOps");
        CHECK(vm.class_count == 62U, "host VM loaded 62/64 classes");

        (void)jvm_vm_gc(&vm);
        uint32_t alloc_before = vm.bytes_allocated;

        rc = jvm_vm_invoke_static(&vm, "Wave24Test", "mathIntLongTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave24Test.mathIntLongTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave24Test", "intBitOpsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave24Test.intBitOpsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave24Test", "longBitOpsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave24Test.longBitOpsTest() == 1");
        CHECK(vm.bytes_allocated == alloc_before,
              "Wave24 Math/Integer/Long helpers perform zero heap allocations");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w24_bad_ops[] = {
            { "mathAbsIntWithObj",    JVM_ERR_VERIFY },
            { "mathAbsLongWithInt",   JVM_ERR_VERIFY },
            { "mathMinIntWithObj",    JVM_ERR_VERIFY },
            { "mathMaxLongWithInt",   JVM_ERR_VERIFY },
            { "intBitCountWithLong",  JVM_ERR_VERIFY },
            { "intRotlWithLongDist",  JVM_ERR_VERIFY },
            { "longNlzWithInt",       JVM_ERR_VERIFY },
            { "longRotrWithLongDist", JVM_ERR_VERIFY },
            { "longCompareWithInt",   JVM_ERR_VERIFY },
            { "unknownMathMethod",    JVM_ERR_NOT_FOUND },
            { "unknownIntegerMethod", JVM_ERR_NOT_FOUND },
            { "unknownLongMethod",    JVM_ERR_NOT_FOUND },
        };
        for (size_t i = 0; i < sizeof(w24_bad_ops) / sizeof(w24_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave24BadOps", w24_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave24BadOps.%s rejected with %d",
                     w24_bad_ops[i].name, (int)w24_bad_ops[i].want);
            CHECK(rc == w24_bad_ops[i].want, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W24");
    }

    /* Wave 25: JVM_MAX_CLASSES=96, String.replace(CharSequence,CharSequence), Arrays.sort/binarySearch([I). */
    {
        static jvm_class_t c_w25, c_w25_bad;
        CHECK(JVM_MAX_CLASSES == 96U, "JVM_MAX_CLASSES == 96");
        CHECK(load_class(&vm, &c_w25, g_class_Wave25Test, sizeof(g_class_Wave25Test)) == 0,
              "load Wave25Test");
        CHECK(load_class(&vm, &c_w25_bad, g_class_Wave25BadOps, sizeof(g_class_Wave25BadOps)) == 0,
              "load Wave25BadOps");
        CHECK(vm.class_count == 64U, "host VM loaded 64/96 classes (exceeds old 64 limit headroom)");

        rc = jvm_vm_invoke_static(&vm, "Wave25Test", "stringReplaceCsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave25Test.stringReplaceCsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave25Test", "arraysSortSearchTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave25Test.arraysSortSearchTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave25Test", "wave25ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 4095,
              "Wave25Test.wave25ErrorsCaught() == 4095 (12-bit error/precedence matrix)");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w25_bad_ops[] = {
            { "replaceUnsupportedTargetCs", JVM_ERR_UNSUPPORTED_OP },
            { "replaceUnsupportedReplCs",   JVM_ERR_UNSUPPORTED_OP },
            { "replaceNonCsTarget",         JVM_ERR_VERIFY },
            { "replaceNonCsRepl",           JVM_ERR_VERIFY },
            { "replaceIntArg",              JVM_ERR_VERIFY },
            { "sortByteArray",              JVM_ERR_VERIFY },
            { "sortRangeByteArray",         JVM_ERR_VERIFY },
            { "sortIntArg",                 JVM_ERR_VERIFY },
            { "sortRangeBadIdx",            JVM_ERR_VERIFY },
            { "bsearchByteArray",           JVM_ERR_VERIFY },
            { "bsearchRangeByteArray",      JVM_ERR_VERIFY },
            { "bsearchBadKey",              JVM_ERR_VERIFY },
            /* Arrays.sort/binarySearch for [J were implemented in Wave 26. */
            { "unknownArraysSortLong",      JVM_OK },
            { "unknownArraysBsearchLong",   JVM_OK },
        };
        for (size_t i = 0; i < sizeof(w25_bad_ops) / sizeof(w25_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave25BadOps", w25_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave25BadOps.%s rejected with %d",
                     w25_bad_ops[i].name, (int)w25_bad_ops[i].want);
            CHECK(rc == w25_bad_ops[i].want, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W25");

        /* Tight-arena GC stress keeping String/StringBuilder/int[] live across allocation & compaction. */
        size_t w25_cap = 16384U;
        uint8_t *w25_buf = (uint8_t *)malloc(w25_cap);
        CHECK(w25_buf != NULL, "malloc w25 gc stress arena");
        if (w25_buf != NULL) {
            static jvm_vm_t w25vm;
            static jvm_class_t w25c;
            jvm_val_t w25_args[1];
            CHECK(jvm_vm_init(&w25vm, w25_buf, w25_cap, NULL) == JVM_OK, "w25vm init");
            CHECK(load_class(&w25vm, &w25c, g_class_Wave25Test, sizeof(g_class_Wave25Test)) == 0,
                  "w25vm load Wave25Test");

            w25_args[0].kind = JVM_VAL_INT;
            w25_args[0].v.i = 150;
            rc = jvm_vm_invoke_static(&w25vm, "Wave25Test", "wave25GcStress", "(I)I", w25_args, 1, &ret);
            CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1200,
                  "wave25GcStress(150) == 1200");
            CHECK(w25vm.gc_runs > 0U, "wave25GcStress triggered GC");
            CHECK(w25vm.bytes_allocated > w25_cap, "wave25GcStress allocated > arena size");

            (void)jvm_vm_gc(&w25vm);
            CHECK(w25vm.objs_used == 0U && w25vm.free_count == 0U &&
                  w25vm.bytes_reclaimed == w25vm.bytes_allocated,
                  "w25vm wave25GcStress reclaimed 100% of slots and payload bytes");
            free(w25_buf);
        }

        /* Verify class table now accepts >64 distinct classes up to JVM_MAX_CLASSES (96). */
        {
            static jvm_vm_t capvm;
            static jvm_class_t dummy_cls[JVM_MAX_CLASSES + 1U];
            static uint8_t dummy_raw[JVM_MAX_CLASSES + 1U][sizeof(g_class_DummyCharSeq)];
            size_t cap_sz = 262144U;
            uint8_t *cap_buf = (uint8_t *)malloc(cap_sz);
            CHECK(cap_buf != NULL, "malloc class-cap test arena");
            if (cap_buf != NULL) {
                CHECK(jvm_vm_init(&capvm, cap_buf, cap_sz, NULL) == JVM_OK, "capvm init");
                const size_t name_len = 12U; /* strlen("DummyCharSeq") */
                size_t name_off = 0U;
                int found_name = 0;
                for (size_t off = 0U; off + name_len <= sizeof(g_class_DummyCharSeq); off++) {
                    if (memcmp(g_class_DummyCharSeq + off, "DummyCharSeq", name_len) == 0) {
                        name_off = off;
                        found_name = 1;
                        break;
                    }
                }
                CHECK(found_name, "located DummyCharSeq class name in fixture bytes");
                int loaded_ok = found_name;
                for (uint32_t i = 0U; loaded_ok && i <= JVM_MAX_CLASSES; i++) {
                    memcpy(dummy_raw[i], g_class_DummyCharSeq, sizeof(g_class_DummyCharSeq));
                    char nm[16];
                    snprintf(nm, sizeof(nm), "DummyCls%04u", (unsigned)i);
                    memcpy(dummy_raw[i] + name_off, nm, name_len);
                    if (jvm_class_parse(&capvm.arena, dummy_raw[i], sizeof(dummy_raw[i]), &dummy_cls[i]) != JVM_OK) {
                        loaded_ok = 0;
                        break;
                    }
                    if (i < JVM_MAX_CLASSES) {
                        if (jvm_vm_add_class(&capvm, &dummy_cls[i]) != JVM_OK) {
                            loaded_ok = 0;
                            break;
                        }
                    }
                }
                CHECK(loaded_ok && capvm.class_count == 96U,
                      "capvm loaded full 96/96 distinct classes (JVM_MAX_CLASSES=96)");
                CHECK(jvm_vm_add_class(&capvm, &dummy_cls[JVM_MAX_CLASSES]) == JVM_ERR_LIMIT,
                      "capvm rejects 97th distinct class with JVM_ERR_LIMIT");
                free(cap_buf);
            }
        }
    }

    /* Wave 26: Arrays.sort/binarySearch([J/[C/[B/[S) & String.compareToIgnoreCase. */
    {
        static jvm_class_t c_w26, c_w26_bad;
        CHECK(load_class(&vm, &c_w26, g_class_Wave26Test, sizeof(g_class_Wave26Test)) == 0,
              "load Wave26Test");
        CHECK(load_class(&vm, &c_w26_bad, g_class_Wave26BadOps, sizeof(g_class_Wave26BadOps)) == 0,
              "load Wave26BadOps");
        CHECK(vm.class_count == 66U, "host VM loaded 66/96 classes");

        rc = jvm_vm_invoke_static(&vm, "Wave26Test", "arraysSortSearchLongTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave26Test.arraysSortSearchLongTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave26Test", "arraysSortSearchCharTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave26Test.arraysSortSearchCharTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave26Test", "arraysSortSearchByteTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave26Test.arraysSortSearchByteTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave26Test", "arraysSortSearchShortTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave26Test.arraysSortSearchShortTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave26Test", "stringCompareToIgnoreCaseTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave26Test.stringCompareToIgnoreCaseTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave26Test", "wave26ErrorsCaught", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 16383,
              "Wave26Test.wave26ErrorsCaught() == 16383 (14-bit error/precedence matrix)");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w26_bad_ops[] = {
            { "sortBoolAsByte",           JVM_ERR_VERIFY },
            { "bsearchBoolAsByte",        JVM_ERR_VERIFY },
            { "sortIntAsLong",            JVM_ERR_VERIFY },
            { "sortIntAsChar",            JVM_ERR_VERIFY },
            { "sortIntAsShort",           JVM_ERR_VERIFY },
            { "bsearchLongBadKey",        JVM_ERR_VERIFY },
            { "bsearchCharBadKey",        JVM_ERR_VERIFY },
            { "bsearchByteBadKey",        JVM_ERR_VERIFY },
            { "bsearchShortBadKey",       JVM_ERR_VERIFY },
            { "sortRangeLongBadIdx",      JVM_ERR_VERIFY },
            { "compareToIcNonString",     JVM_ERR_VERIFY },
            { "compareToIcIntArg",        JVM_ERR_VERIFY },
            { "unknownArraysSortBool",    JVM_ERR_NOT_FOUND },
            { "unknownArraysBsearchBool", JVM_ERR_NOT_FOUND },
        };
        for (size_t i = 0; i < sizeof(w26_bad_ops) / sizeof(w26_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave26BadOps", w26_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave26BadOps.%s rejected with %d",
                     w26_bad_ops[i].name, (int)w26_bad_ops[i].want);
            CHECK(rc == w26_bad_ops[i].want, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W26");
    }

    /* Wave 27: Integer/Long radix formatting & Arrays.equals primitive overloads verification. */
    {
        static jvm_class_t c_w27, c_w27_bad;
        CHECK(load_class(&vm, &c_w27, g_class_Wave27Test, sizeof(g_class_Wave27Test)) == 0,
              "load Wave27Test");
        CHECK(load_class(&vm, &c_w27_bad, g_class_Wave27BadOps, sizeof(g_class_Wave27BadOps)) == 0,
              "load Wave27BadOps");
        CHECK(vm.class_count == 68U, "host VM loaded 68/96 classes");

        rc = jvm_vm_invoke_static(&vm, "Wave27Test", "intRadixFormatTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave27Test.intRadixFormatTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave27Test", "longRadixFormatTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave27Test.longRadixFormatTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave27Test", "arraysEqualsAllPrimsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave27Test.arraysEqualsAllPrimsTest() == 1");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w27_bad_ops[] = {
            { "intToStringLongVal",          JVM_ERR_VERIFY },
            { "intToStringBadRadix",         JVM_ERR_VERIFY },
            { "intToHexLongArg",             JVM_ERR_VERIFY },
            { "intToBinStrArg",              JVM_ERR_VERIFY },
            { "intToOctLongArg",             JVM_ERR_VERIFY },
            { "longToStringIntVal",          JVM_ERR_VERIFY },
            { "longToStringBadRadix",        JVM_ERR_VERIFY },
            { "longToHexIntArg",             JVM_ERR_VERIFY },
            { "longToBinStrArg",             JVM_ERR_VERIFY },
            { "longToOctIntArg",             JVM_ERR_VERIFY },
            /* Implemented in Wave 28. */
            { "unknownIntToUnsignedString",  JVM_OK },
            { "unknownLongToUnsignedString", JVM_OK },
            { "unknownIntToStringOneArg",    JVM_OK },
            { "unknownLongToStringOneArg",   JVM_OK },
        };
        for (size_t i = 0; i < sizeof(w27_bad_ops) / sizeof(w27_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave27BadOps", w27_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave27BadOps.%s rejected with %d",
                     w27_bad_ops[i].name, (int)w27_bad_ops[i].want);
            CHECK(rc == w27_bad_ops[i].want, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W27");
    }

    /* Wave 28: Integer/Long decimal & unsigned formatting and radix parsing verification. */
    {
        static jvm_class_t c_w28, c_w28_bad;
        CHECK(load_class(&vm, &c_w28, g_class_Wave28Test, sizeof(g_class_Wave28Test)) == 0,
              "load Wave28Test");
        CHECK(load_class(&vm, &c_w28_bad, g_class_Wave28BadOps, sizeof(g_class_Wave28BadOps)) == 0,
              "load Wave28BadOps");
        CHECK(vm.class_count == 70U, "host VM loaded 70/96 classes");

        rc = jvm_vm_invoke_static(&vm, "Wave28Test", "intFormatTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave28Test.intFormatTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave28Test", "intParseRadixTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave28Test.intParseRadixTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave28Test", "longFormatTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave28Test.longFormatTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave28Test", "longParseRadixTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave28Test.longParseRadixTest() == 1");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w28_bad_ops[] = {
            { "intToStringOneLongArg",           JVM_ERR_VERIFY },
            { "intToUnsignedStringLongArg",      JVM_ERR_VERIFY },
            { "intToUnsignedStringRadixLongVal", JVM_ERR_VERIFY },
            { "intToUnsignedStringRadixBadRadix",JVM_ERR_VERIFY },
            { "intParseRadixIntStrArg",          JVM_ERR_VERIFY },
            { "intParseRadixBadRadixType",       JVM_ERR_VERIFY },
            { "intParseRadixNonStringObj",       JVM_ERR_VERIFY },
            { "longToStringOneIntArg",           JVM_ERR_VERIFY },
            { "longToUnsignedStringIntArg",      JVM_ERR_VERIFY },
            { "longToUnsignedStringRadixIntVal", JVM_ERR_VERIFY },
            { "longToUnsignedStringRadixBadRadix", JVM_ERR_VERIFY },
            { "longParseRadixIntStrArg",         JVM_ERR_VERIFY },
            { "longParseRadixBadRadixType",      JVM_ERR_VERIFY },
            { "longParseRadixNonStringObj",      JVM_ERR_VERIFY },
            /* Implemented in Wave 29. */
            { "unknownIntParseUnsignedInt",      JVM_OK },
            { "unknownLongParseUnsignedLong",    JVM_OK },
        };
        for (size_t i = 0; i < sizeof(w28_bad_ops) / sizeof(w28_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave28BadOps", w28_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave28BadOps.%s rejected with %d",
                     w28_bad_ops[i].name, (int)w28_bad_ops[i].want);
            CHECK(rc == w28_bad_ops[i].want, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W28");
    }

    /* Wave 29: Integer/Long unsigned parsing, comparison, division, and remainder verification. */
    {
        static jvm_class_t c_w29, c_w29_bad;
        CHECK(load_class(&vm, &c_w29, g_class_Wave29Test, sizeof(g_class_Wave29Test)) == 0,
              "load Wave29Test");
        CHECK(load_class(&vm, &c_w29_bad, g_class_Wave29BadOps, sizeof(g_class_Wave29BadOps)) == 0,
              "load Wave29BadOps");
        CHECK(vm.class_count == 72U, "host VM loaded 72/96 classes");

        rc = jvm_vm_invoke_static(&vm, "Wave29Test", "intUnsignedParseTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave29Test.intUnsignedParseTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave29Test", "intUnsignedOpsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave29Test.intUnsignedOpsTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave29Test", "longUnsignedParseTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave29Test.longUnsignedParseTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave29Test", "longUnsignedOpsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave29Test.longUnsignedOpsTest() == 1");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w29_bad_ops[] = {
            { "intParseUintOneIntArg",       JVM_ERR_VERIFY },
            { "intParseUintOneNonStr",       JVM_ERR_VERIFY },
            { "intParseUintRadixBadRadix",   JVM_ERR_VERIFY },
            { "intCompareUintLongArg",       JVM_ERR_VERIFY },
            { "intDivideUintLongArg",        JVM_ERR_VERIFY },
            { "intRemUintStrArg",            JVM_ERR_VERIFY },
            { "longParseUlongOneIntArg",     JVM_ERR_VERIFY },
            { "longParseUlongOneNonStr",     JVM_ERR_VERIFY },
            { "longParseUlongRadixBadRadix", JVM_ERR_VERIFY },
            { "longCompareUintIntArg",       JVM_ERR_VERIFY },
            { "longDivideUintIntArg",        JVM_ERR_VERIFY },
            { "longRemUintStrArg",           JVM_ERR_VERIFY },
            { "unknownIntParseUintSlice",    JVM_ERR_NOT_FOUND },
            { "unknownLongParseUlongSlice",  JVM_ERR_NOT_FOUND },
            { "unknownIntDivUintBadRet",     JVM_ERR_NOT_FOUND },
            { "unknownLongDivUintBadRet",    JVM_ERR_NOT_FOUND },
        };
        for (size_t i = 0; i < sizeof(w29_bad_ops) / sizeof(w29_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave29BadOps", w29_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave29BadOps.%s rejected with %d",
                     w29_bad_ops[i].name, (int)w29_bad_ops[i].want);
            CHECK(rc == w29_bad_ops[i].want, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W29");
    }

    /* Wave 30: boxed primitives (Integer, Long, Boolean, Byte, Short, Character, Number). */
    {
        static jvm_class_t c_w30, c_w30_bad;
        CHECK(load_class(&vm, &c_w30, g_class_Wave30Test, sizeof(g_class_Wave30Test)) == 0,
              "load Wave30Test");
        CHECK(load_class(&vm, &c_w30_bad, g_class_Wave30BadOps, sizeof(g_class_Wave30BadOps)) == 0,
              "load Wave30BadOps");
        CHECK(vm.class_count == 74U, "host VM loaded 74/96 classes");

        rc = jvm_vm_invoke_static(&vm, "Wave30Test", "integerBoxingTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave30Test.integerBoxingTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave30Test", "longBoxingTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave30Test.longBoxingTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave30Test", "smallBoxingTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave30Test.smallBoxingTest() == 1");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w30_bad_ops[] = {
            { "intValueOfLongArg",       JVM_ERR_VERIFY },
            { "longValueOfIntArg",       JVM_ERR_VERIFY },
            { "boolValueOfStrArg",       JVM_ERR_VERIFY },
            { "byteValueOfLongArg",      JVM_ERR_VERIFY },
            { "shortValueOfStrArg",      JVM_ERR_VERIFY },
            { "charValueOfLongArg",      JVM_ERR_VERIFY },
            { "intValueOfStrIntArg",     JVM_ERR_VERIFY },
            { "intValueOfStrNonStr",     JVM_ERR_VERIFY },
            { "intValueOfStrBadRadix",   JVM_ERR_VERIFY },
            { "longValueOfStrIntArg",    JVM_ERR_VERIFY },
            { "longValueOfStrNonStr",    JVM_ERR_VERIFY },
            { "longValueOfStrBadRadix",  JVM_ERR_VERIFY },
            { "intEqualsIntArg",         JVM_ERR_VERIFY },
            { "forgedIntValueOnLong",    JVM_ERR_NOT_FOUND },
            { "forgedBoolValueOnInt",    JVM_ERR_NOT_FOUND },
            { "forgedNumberValueOnBool", JVM_ERR_NOT_FOUND },
            { "forgedCharValueOnShort",  JVM_ERR_NOT_FOUND },
            { "unknownIntValueOfBadRet", JVM_ERR_NOT_FOUND },
            { "unknownBoolValueOfStr",   JVM_ERR_NOT_FOUND },
            { "newIntegerUnsupported",   JVM_ERR_NOT_FOUND },
            { "newNumberUnsupported",    JVM_ERR_NOT_FOUND },
        };
        for (size_t i = 0; i < sizeof(w30_bad_ops) / sizeof(w30_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave30BadOps", w30_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave30BadOps.%s rejected with %d",
                     w30_bad_ops[i].name, (int)w30_bad_ops[i].want);
            CHECK(rc == w30_bad_ops[i].want, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W30");
    }

    /* Wave 31: Boolean/Byte/Short/Character static helpers & boxed Comparable.compareTo. */
    {
        static jvm_class_t c_w31, c_w31_bad;
        CHECK(load_class(&vm, &c_w31, g_class_Wave31Test, sizeof(g_class_Wave31Test)) == 0,
              "load Wave31Test");
        CHECK(load_class(&vm, &c_w31_bad, g_class_Wave31BadOps, sizeof(g_class_Wave31BadOps)) == 0,
              "load Wave31BadOps");
        CHECK(vm.class_count == 76U, "host VM loaded 76/96 classes");

        rc = jvm_vm_invoke_static(&vm, "Wave31Test", "smallStaticHelpersTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave31Test.smallStaticHelpersTest() == 1");
        rc = jvm_vm_invoke_static(&vm, "Wave31Test", "comparableCompareToTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave31Test.comparableCompareToTest() == 1");

        static const struct {
            const char *name;
            jvm_status_t want;
        } w31_bad_ops[] = {
            { "boolParseBadArg",          JVM_ERR_VERIFY },
            { "boolParseNonStr",          JVM_ERR_VERIFY },
            { "boolToStringLongArg",      JVM_ERR_VERIFY },
            { "boolCompareLongArg",       JVM_ERR_VERIFY },
            { "byteParseIntArg",          JVM_ERR_VERIFY },
            { "byteParseNonStr",          JVM_ERR_VERIFY },
            { "byteParseBadRadixType",    JVM_ERR_VERIFY },
            { "byteToStringLongArg",      JVM_ERR_VERIFY },
            { "byteCompareLongArg",       JVM_ERR_VERIFY },
            { "shortParseIntArg",         JVM_ERR_VERIFY },
            { "shortParseNonStr",         JVM_ERR_VERIFY },
            { "shortParseBadRadixType",   JVM_ERR_VERIFY },
            { "shortToStringLongArg",     JVM_ERR_VERIFY },
            { "shortCompareLongArg",      JVM_ERR_VERIFY },
            { "charToStringLongArg",      JVM_ERR_VERIFY },
            { "charCompareLongArg",       JVM_ERR_VERIFY },
            { "intCompareToIntArg",       JVM_ERR_VERIFY },
            { "comparableCompareToIntArg",JVM_ERR_VERIFY },
            { "forgedIntCompareToLongDesc",JVM_ERR_NOT_FOUND },
            { "forgedNumberCompareTo",    JVM_ERR_NOT_FOUND },
            { "forgedIntCompareToOnLong", JVM_ERR_NOT_FOUND },
            { "unknownComparableMethod",  JVM_ERR_NOT_FOUND },
            { "unknownComparableBadDesc", JVM_ERR_NOT_FOUND },
            { "unknownBoolParseRadix",    JVM_ERR_NOT_FOUND },
        };
        for (size_t i = 0; i < sizeof(w31_bad_ops) / sizeof(w31_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave31BadOps", w31_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave31BadOps.%s rejected with %d",
                     w31_bad_ops[i].name, (int)w31_bad_ops[i].want);
            CHECK(rc == w31_bad_ops[i].want, msg);
        }

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W31");
    }

    /* Wave 32: capability-scoped rbt/cap/Vfs + multi-class CapReportApp. */
    {
        static jvm_class_t c_al, c_hm, c_entry, c_app, c_w32_bad;
        CHECK(load_class(&vm, &c_al, g_class_ArrayList, sizeof(g_class_ArrayList)) == 0,
              "load java/util/ArrayList");
        CHECK(load_class(&vm, &c_hm, g_class_HashMap, sizeof(g_class_HashMap)) == 0,
              "load java/util/HashMap");
        CHECK(load_class(&vm, &c_entry, g_class_CapReportEntry, sizeof(g_class_CapReportEntry)) == 0,
              "load CapReportEntry");
        CHECK(load_class(&vm, &c_app, g_class_CapReportApp, sizeof(g_class_CapReportApp)) == 0,
              "load CapReportApp");
        CHECK(load_class(&vm, &c_w32_bad, g_class_CapReportBadOps, sizeof(g_class_CapReportBadOps)) == 0,
              "load CapReportBadOps");
        CHECK(vm.class_count == 81U, "host VM loaded 81/96 classes");

        memset(&g_w32, 0, sizeof(g_w32));
        g_w32.expected_pkg_cap = 1ULL;
        g_w32.expected_vfs_cap = 3ULL;
        g_w32.byte_quota = 4096U;
        g_w32.next_fd = 1;

        jvm_caps_t saved_caps = vm.caps;
        vm.caps.ctx = &g_w32;
        vm.caps.pkg_cap = 1ULL;
        vm.caps.vfs_cap = 3ULL;
        vm.caps.allow_pkg = 1U;
        vm.caps.allow_vfs = 1U;
        vm.caps.pkg_open_asset = w32_pkg_open;
        vm.caps.pkg_read_asset = w32_pkg_read;
        vm.caps.pkg_close_asset = w32_pkg_close;
        vm.caps.vfs_last_err = w32_vfs_last_err;
        vm.caps.vfs_open = w32_vfs_open;
        vm.caps.vfs_read = w32_vfs_read;
        vm.caps.vfs_write = w32_vfs_write;
        vm.caps.vfs_stat = w32_vfs_stat;
        vm.caps.vfs_mkdir = w32_vfs_mkdir;
        vm.caps.vfs_list = w32_vfs_list;
        vm.caps.vfs_rename = w32_vfs_rename;
        vm.caps.vfs_truncate = w32_vfs_truncate;
        vm.caps.vfs_close = w32_vfs_close;

        rc = jvm_vm_invoke_static(&vm, "CapReportApp", "run", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "CapReportApp.run() == 1");
        CHECK(g_w32.pkg_opens == 2 && g_w32.pkg_closes == 2,
              "CapReportApp opened and closed both Packages/1 assets");
        CHECK(g_w32.vfs_opens > 0 && g_w32.vfs_opens == g_w32.vfs_closes,
              "CapReportApp closed every opened Vfs fd");
        CHECK(w32_node_find(&g_w32, "reports", 7U) >= 0,
              "reports directory created in Vfs");
        CHECK(w32_node_find(&g_w32, "reports/draft.txt", 17U) < 0,
              "reports/draft.txt renamed away in Vfs");
        int final_idx = w32_node_find(&g_w32, "reports/final.txt", 17U);
        CHECK(final_idx >= 0 && g_w32.nodes[final_idx].size == 16U &&
              memcmp(g_w32.nodes[final_idx].data, "hello=from-packa", 16U) == 0,
              "reports/final.txt truncated to 16 bytes with exact prefix");

        rc = jvm_vm_invoke_static(&vm, "CapReportApp", "vfsErrorsTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 4095,
              "CapReportApp.vfsErrorsTest() == 4095");

        rc = jvm_vm_invoke_static(&vm, "CapReportBadOps", "unknownVfsMethod", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "CapReportBadOps.unknownVfsMethod throws SecurityException");

        /* Backend byte quota exceeded throws OutOfMemoryError. */
        memset(&g_w32, 0, sizeof(g_w32));
        g_w32.expected_pkg_cap = 1ULL;
        g_w32.expected_vfs_cap = 3ULL;
        g_w32.byte_quota = 20U;
        g_w32.next_fd = 1;
        rc = jvm_vm_invoke_static(&vm, "CapReportApp", "run", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              strcmp(vm.last_exception, "java/lang/OutOfMemoryError") == 0,
              "CapReportApp.run() under 20-byte quota throws OutOfMemoryError");

        /* Revoked capability rejects all 9 Vfs operations with SecurityException. */
        memset(&g_w32, 0, sizeof(g_w32));
        g_w32.expected_pkg_cap = 1ULL;
        g_w32.expected_vfs_cap = 3ULL;
        g_w32.byte_quota = 4096U;
        g_w32.revoked = 1;
        g_w32.next_fd = 1;
        rc = jvm_vm_invoke_static(&vm, "CapReportApp", "capDeniedTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 511,
              "revoked vfs_cap denies all 9 Vfs methods");

        /* Missing capability (allow_vfs=0) rejects all 9 Vfs operations with SecurityException. */
        vm.caps.allow_vfs = 0U;
        vm.caps.vfs_cap = 0ULL;
        rc = jvm_vm_invoke_static(&vm, "CapReportApp", "capDeniedTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 511,
              "missing vfs_cap denies all 9 Vfs methods");

        vm.caps = saved_caps;

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W32");
    }

    /* Wave 33: capability-scoped rbt/cap/Log, rbt/cap/Vfs.{unlink,revoke} & I/O hardening. */
    {
        static jvm_class_t c_w33, c_w33_bad;
        CHECK(load_class(&vm, &c_w33, g_class_Wave33Test, sizeof(g_class_Wave33Test)) == 0,
              "load Wave33Test");
        CHECK(load_class(&vm, &c_w33_bad, g_class_Wave33BadOps, sizeof(g_class_Wave33BadOps)) == 0,
              "load Wave33BadOps");
        CHECK(vm.class_count == 83U, "host VM loaded 83/96 classes");

        memset(&g_w32, 0, sizeof(g_w32));
        g_w32.expected_pkg_cap = 1ULL;
        g_w32.expected_log_cap = 2ULL;
        g_w32.expected_vfs_cap = 3ULL;
        g_w32.byte_quota = 4096U;
        g_w32.next_fd = 1;

        jvm_caps_t saved_caps = vm.caps;
        vm.caps.ctx = &g_w32;
        vm.caps.pkg_cap = 1ULL;
        vm.caps.log_cap = 2ULL;
        vm.caps.vfs_cap = 3ULL;
        vm.caps.allow_pkg = 1U;
        vm.caps.allow_log = 1U;
        vm.caps.allow_vfs = 1U;
        vm.caps.pkg_open_asset = w32_pkg_open;
        vm.caps.pkg_read_asset = w32_pkg_read;
        vm.caps.pkg_close_asset = w32_pkg_close;
        vm.caps.write_log = w33_write_log;
        vm.caps.vfs_last_err = w32_vfs_last_err;
        vm.caps.vfs_open = w32_vfs_open;
        vm.caps.vfs_read = w32_vfs_read;
        vm.caps.vfs_write = w32_vfs_write;
        vm.caps.vfs_stat = w32_vfs_stat;
        vm.caps.vfs_mkdir = w32_vfs_mkdir;
        vm.caps.vfs_list = w32_vfs_list;
        vm.caps.vfs_rename = w32_vfs_rename;
        vm.caps.vfs_truncate = w32_vfs_truncate;
        vm.caps.vfs_close = w32_vfs_close;
        vm.caps.vfs_unlink = w33_vfs_unlink;
        vm.caps.vfs_revoke = w33_vfs_revoke;

        rc = jvm_vm_invoke_static(&vm, "Wave33Test", "logWriteTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1,
              "Wave33Test.logWriteTest() == 1");
        CHECK(g_w32.log_len == 13U && memcmp(g_w32.log_buf, "[JVM] hello!\n", 13U) == 0,
              "rbt/cap/Log captured exact 13 bytes");

        rc = jvm_vm_invoke_static(&vm, "Wave33Test", "vfsUnlinkTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 1 && g_w32.vfs_unlinks == 1,
              "Wave33Test.vfsUnlinkTest() == 1 and unlinked file");

        /* Hardening: invalid dirent names from backend throw IllegalArgumentException. */
        for (int mode = 1; mode <= 4; mode++) {
            char msg[96];
            g_w32.bad_list_name_mode = mode;
            rc = jvm_vm_invoke_static(&vm, "Wave33Test", "callListRoot", "()I", NULL, 0, &ret);
            snprintf(msg, sizeof(msg), "Vfs.list rejects invalid dirent mode %d", mode);
            CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
                  strcmp(vm.last_exception, "java/lang/IllegalArgumentException") == 0, msg);
        }
        g_w32.bad_list_name_mode = 0;

        /* Hardening: callback byte-count overflow throws IllegalArgumentException. */
        g_w32.bad_read_overflow = 1;
        rc = jvm_vm_invoke_static(&vm, "Wave33Test", "callPkgReadOverflow", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              strcmp(vm.last_exception, "java/lang/IllegalArgumentException") == 0,
              "Pkg.readAsset rejects over-length callback return");
        rc = jvm_vm_invoke_static(&vm, "Wave33Test", "callVfsReadOverflow", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              strcmp(vm.last_exception, "java/lang/IllegalArgumentException") == 0,
              "Vfs.read rejects over-length callback return");
        g_w32.bad_read_overflow = 0;

        g_w32.bad_write_overflow = 1;
        rc = jvm_vm_invoke_static(&vm, "Wave33Test", "callVfsWriteOverflow", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              strcmp(vm.last_exception, "java/lang/IllegalArgumentException") == 0,
              "Vfs.write rejects over-length callback return");
        g_w32.bad_write_overflow = 0;

        /* Malformed operand & unknown method checks. */
        static const struct {
            const char *name;
            jvm_status_t want;
            const char *ex;
        } w33_bad_ops[] = {
            { "logWriteStrNonStr",   JVM_ERR_VERIFY,      NULL },
            { "logWriteBytesIntArr", JVM_ERR_VERIFY,      NULL },
            { "logWriteBytesBadLen", JVM_ERR_VERIFY,      NULL },
            { "vfsUnlinkNonStr",     JVM_ERR_VERIFY,      NULL },
            { "vfsUnlinkIntArg",     JVM_ERR_VERIFY,      NULL },
            { "unknownLogMethod",    JVM_ERR_UNCAUGHT_EX, "java/lang/SecurityException" },
            { "unknownVfsChmod",     JVM_ERR_UNCAUGHT_EX, "java/lang/SecurityException" },
        };
        for (size_t i = 0; i < sizeof(w33_bad_ops) / sizeof(w33_bad_ops[0]); i++) {
            char msg[128];
            rc = jvm_vm_invoke_static(&vm, "Wave33BadOps", w33_bad_ops[i].name, "()V", NULL, 0, NULL);
            snprintf(msg, sizeof(msg), "Wave33BadOps.%s rejected", w33_bad_ops[i].name);
            CHECK(rc == w33_bad_ops[i].want &&
                  (w33_bad_ops[i].ex == NULL || strcmp(vm.last_exception, w33_bad_ops[i].ex) == 0), msg);
        }

        /* Revoke via Vfs.revoke() sets backend revoked AND clears VM caps (defense-in-depth). */
        rc = jvm_vm_invoke_static(&vm, "Wave33Test", "vfsRevokeTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 127 &&
              g_w32.vfs_revokes == 1 && g_w32.revoked == 1 &&
              vm.caps.allow_vfs == 0U && vm.caps.vfs_cap == 0ULL,
              "Wave33Test.vfsRevokeTest() == 127 and dropped VM vfs_cap");

        /* Backend-revoked caps reject all 4 new ops with SecurityException. */
        vm.caps.allow_vfs = 1U;
        vm.caps.vfs_cap = 3ULL;
        rc = jvm_vm_invoke_static(&vm, "Wave33Test", "capDeniedTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 15,
              "backend-revoked log/vfs caps deny all 4 W33 methods");

        /* Missing caps reject all 4 new ops with SecurityException. */
        vm.caps.allow_log = 0U;
        vm.caps.log_cap = 0ULL;
        vm.caps.allow_vfs = 0U;
        vm.caps.vfs_cap = 0ULL;
        rc = jvm_vm_invoke_static(&vm, "Wave33Test", "capDeniedTest", "()I", NULL, 0, &ret);
        CHECK(rc == JVM_OK && ret.kind == JVM_VAL_INT && ret.v.i == 15,
              "missing log/vfs caps deny all 4 W33 methods");

        vm.caps = saved_caps;

        /* Verify java/lang/System remains strictly denied. */
        rc = jvm_vm_invoke_static(&vm, "Wave6BadOps", "systemArraycopyDenied", "()V", NULL, 0, NULL);
        CHECK(rc == JVM_ERR_UNCAUGHT_EX &&
              vm.last_exception[0] != '\0' &&
              strcmp(vm.last_exception, "java/lang/SecurityException") == 0,
              "java/lang/System.arraycopy remains strictly denied in W33");
    }

    (void)jvm_vm_gc(&vm);

    free(arena_buf);
    printf("Results: %d passed, %d failed\n", g_pass, g_fail);
    return (g_fail == 0) ? 0 : 1;
}
