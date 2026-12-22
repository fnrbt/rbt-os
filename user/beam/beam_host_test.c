/* Host test harness for the rbt-os capability-scoped BEAM VM.
 * Built with: gcc -std=c11 -O2 -Wall -Wextra -Werror
 */
#include "beam.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ========================================================================= */
/* Tracked page allocator (verifies zero leaks & isolated per-proc arenas)   */
/* ========================================================================= */

typedef struct host_alloc_ctx {
    uint64_t allocs;
    uint64_t frees;
    uint64_t bytes_live;
} host_alloc_ctx_t;

static void *host_alloc_pages(void *ctx, size_t bytes) {
    host_alloc_ctx_t *a = (host_alloc_ctx_t *)ctx;
    void *p = calloc(1U, bytes);
    if (p != NULL) {
        a->allocs++;
        a->bytes_live += bytes;
    }
    return p;
}

static void host_free_pages(void *ctx, void *ptr, size_t bytes) {
    host_alloc_ctx_t *a = (host_alloc_ctx_t *)ctx;
    if (ptr != NULL) {
        a->frees++;
        a->bytes_live -= bytes;
        free(ptr);
    }
}

/* Real kernel-provisioned Packages/1 "pal-test" hello.txt & config.txt assets (os/pal_probe.fs). */
static const uint8_t k_pal_hello_bytes[] = "from-packages-1";
static const uint64_t k_pal_hello_hi = 0xF694CE8DD5ED3057ULL;
static const uint64_t k_pal_hello_lo = 0x69B458AD8C5C2657ULL;
static const uint64_t k_pal_hello_size = sizeof(k_pal_hello_bytes) - 1U;

static const uint8_t k_pal_config_bytes[] = "rbt-pal-w2-config";
static const uint64_t k_pal_config_hi = 0xFB7E1B4715060B78ULL;
static const uint64_t k_pal_config_lo = 0xBAF03003C07846C4ULL;
static const uint64_t k_pal_config_size = sizeof(k_pal_config_bytes) - 1U;

/* ========================================================================= */
/* Deterministic mock capability provider                                    */
/* ========================================================================= */

typedef struct host_cap_ctx {
    int granted;
    int revoked;
    uint64_t clock_ns;
    uint64_t expected_hi;
    uint64_t expected_lo;
    uint64_t asset_size;
    const uint8_t *asset_data;
    int64_t open_handle;
    char log_buf[512];
    size_t log_len;
} host_cap_ctx_t;

static int mock_clock_ns(void *ctx, uint64_t *out_ns) {
    host_cap_ctx_t *c = (host_cap_ctx_t *)ctx;
    if (!c->granted) {
        return -1;
    }
    c->clock_ns += 1000000ULL;
    *out_ns = c->clock_ns;
    return 0;
}

static int mock_get_random(void *ctx, void *buf, size_t len) {
    host_cap_ctx_t *c = (host_cap_ctx_t *)ctx;
    if (!c->granted) {
        return -1;
    }
    uint8_t *p = (uint8_t *)buf;
    for (size_t i = 0; i < len; i++) {
        p[i] = (uint8_t)(0xA5U ^ (uint8_t)(i * 17U));
    }
    return 0;
}

static int mock_pkg_open(void *ctx, uint64_t hi, uint64_t lo,
                         int64_t *out_handle, uint64_t *out_size) {
    host_cap_ctx_t *c = (host_cap_ctx_t *)ctx;
    if (!c->granted) {
        return -1;
    }
    if (hi != c->expected_hi || lo != c->expected_lo) {
        return -1;
    }
    c->open_handle = 7;
    *out_handle = 7;
    *out_size = c->asset_size;
    return 0;
}

static int mock_pkg_read(void *ctx, int64_t handle, uint64_t offset,
                         void *dst, size_t len, int64_t *out_read) {
    host_cap_ctx_t *c = (host_cap_ctx_t *)ctx;
    if (c->revoked) {
        return -BEAM_CAP_ERR_REVOKED;
    }
    if (!c->granted) {
        return -BEAM_CAP_ERR_PERM;
    }
    if (handle != c->open_handle || c->open_handle <= 0) {
        return -BEAM_CAP_ERR_NOENT;
    }
    if (offset >= c->asset_size) {
        *out_read = 0;
        return 0;
    }
    size_t avail = (size_t)(c->asset_size - offset);
    size_t n = (len < avail) ? len : avail;
    if (n > 0U && c->asset_data != NULL) {
        memcpy(dst, c->asset_data + offset, n);
    }
    *out_read = (int64_t)n;
    return 0;
}

static int mock_pkg_close(void *ctx, int64_t handle) {
    host_cap_ctx_t *c = (host_cap_ctx_t *)ctx;
    if (c->revoked) {
        return -BEAM_CAP_ERR_REVOKED;
    }
    if (!c->granted) {
        return -BEAM_CAP_ERR_PERM;
    }
    if (handle != c->open_handle || c->open_handle <= 0) {
        return -BEAM_CAP_ERR_NOENT;
    }
    c->open_handle = 0;
    return 0;
}

static int mock_write_log(void *ctx, const void *buf, size_t len, int64_t *out_written) {
    host_cap_ctx_t *c = (host_cap_ctx_t *)ctx;
    if (c->revoked) {
        return -BEAM_CAP_ERR_REVOKED;
    }
    if (!c->granted) {
        return -BEAM_CAP_ERR_PERM;
    }
    if (len > BEAM_CAP_LOG_MAX_BYTES) {
        return -BEAM_CAP_ERR_INVAL;
    }
    if (c->log_len + len <= sizeof(c->log_buf)) {
        memcpy(c->log_buf + c->log_len, buf, len);
        c->log_len += len;
    }
    *out_written = (int64_t)len;
    return 0;
}

/* ========================================================================= */
/* Helpers                                                                   */
/* ========================================================================= */

static int g_failures = 0;

#define CHECK(cond, msg) do {                                      \
    if (!(cond)) {                                                 \
        fprintf(stderr, "FAIL [%s:%d]: %s\n", __FILE__, __LINE__, msg); \
        g_failures++;                                              \
        return 1;                                                  \
    }                                                              \
} while (0)

static uint8_t *load_file(const char *path, size_t *out_len) {
    FILE *f = fopen(path, "rb");
    if (f == NULL) {
        return NULL;
    }
    if (fseek(f, 0, SEEK_END) != 0) {
        fclose(f);
        return NULL;
    }
    long sz = ftell(f);
    if (sz < 0 || fseek(f, 0, SEEK_SET) != 0) {
        fclose(f);
        return NULL;
    }
    uint8_t *buf = (uint8_t *)malloc((size_t)sz);
    if (buf == NULL) {
        fclose(f);
        return NULL;
    }
    if (sz > 0 && fread(buf, 1U, (size_t)sz, f) != (size_t)sz) {
        free(buf);
        fclose(f);
        return NULL;
    }
    fclose(f);
    *out_len = (size_t)sz;
    return buf;
}

static int is_ok_int_tuple(const beam_vm_t *vm, const beam_term_t *buf, uint32_t words,
                           beam_term_t res, int64_t expected) {
    uint32_t ar = 0;
    beam_term_t e0 = 0, e1 = 0;
    if (beam_buf_tuple_arity(buf, words, res, &ar) != BEAM_OK || ar != 2U) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, res, 0U, &e0) != BEAM_OK ||
        beam_buf_tuple_elem(buf, words, res, 1U, &e1) != BEAM_OK) {
        return 0;
    }
    return e0 == beam_make_atom(vm->a_ok) &&
           beam_term_tag(e1) == BEAM_TT_INT &&
           beam_get_int(e1) == expected;
}

static int is_ok_atom_tuple(const beam_vm_t *vm, const beam_term_t *buf, uint32_t words,
                            beam_term_t res, const char *atom_name) {
    uint32_t ar = 0;
    beam_term_t e0 = 0, e1 = 0;
    if (beam_buf_tuple_arity(buf, words, res, &ar) != BEAM_OK || ar != 2U) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, res, 0U, &e0) != BEAM_OK ||
        beam_buf_tuple_elem(buf, words, res, 1U, &e1) != BEAM_OK) {
        return 0;
    }
    if (e0 != beam_make_atom(vm->a_ok) || beam_term_tag(e1) != BEAM_TT_ATOM) {
        return 0;
    }
    uint8_t nlen = 0;
    const char *got = beam_vm_atom_name(vm, beam_get_atom(e1), &nlen);
    return got != NULL && strlen(atom_name) == nlen && memcmp(got, atom_name, nlen) == 0;
}

/* ========================================================================= */
/* Compact-term & malformed IFF negative tests                               */
/* ========================================================================= */

static int test_operand_decoder(void) {
    beam_operand_t op;
    size_t pos;

    /* u(5) = 0x50 */
    const uint8_t b1[] = { 0x50 };
    pos = 0;
    CHECK(beam_decode_operand(b1, sizeof(b1), &pos, &op) == BEAM_OK, "decode u(5)");
    CHECK(op.tag == BEAM_TAG_U && op.val == 5 && pos == 1, "u(5) value");

    /* u(300): hi=1 -> (1<<5)|0x08|0 = 0x28, lo = 44 = 0x2C */
    const uint8_t b2[] = { 0x28, 0x2C };
    pos = 0;
    CHECK(beam_decode_operand(b2, sizeof(b2), &pos, &op) == BEAM_OK, "decode u(300)");
    CHECK(op.tag == BEAM_TAG_U && op.val == 300 && pos == 2, "u(300) value");

    /* i(-1): 2-byte signed two's complement: ((2-2)<<5)|0x18|1 = 0x19, 0xFF, 0xFF */
    const uint8_t b3[] = { 0x19, 0xFF, 0xFF };
    pos = 0;
    CHECK(beam_decode_operand(b3, sizeof(b3), &pos, &op) == BEAM_OK, "decode i(-1)");
    CHECK(op.tag == BEAM_TAG_I && op.val == -1 && pos == 3, "i(-1) value");

    /* truncated 2-byte operand */
    const uint8_t b4[] = { 0x28 };
    pos = 0;
    CHECK(beam_decode_operand(b4, sizeof(b4), &pos, &op) == BEAM_ERR_TRUNCATED,
          "reject truncated 2-byte operand");

    /* extended literal z=4, u(3) */
    const uint8_t b5[] = { 0x47, 0x30 };
    pos = 0;
    CHECK(beam_decode_operand(b5, sizeof(b5), &pos, &op) == BEAM_OK, "decode z literal");
    CHECK(op.tag == BEAM_TAG_Z && op.z_subtag == BEAM_Z_LITERAL && op.val == 3, "z literal value");

    /* invalid z subtag */
    const uint8_t b6[] = { 0xF7, 0x00 };
    pos = 0;
    CHECK(beam_decode_operand(b6, sizeof(b6), &pos, &op) == BEAM_ERR_BAD_OPERAND,
          "reject invalid z subtag");

    printf("PASS: test_operand_decoder\n");
    return 0;
}

static int test_malformed_iff(const uint8_t *valid_beam, size_t valid_len) {
    beam_module_t mod;

    /* 1. Too short */
    const uint8_t tiny[] = { 'F', 'O', 'R', '1', 0, 0, 0, 4 };
    CHECK(beam_iff_parse(tiny, sizeof(tiny), &mod) != BEAM_OK, "reject tiny file");

    /* 2. Bad FOR1 magic */
    uint8_t *bad = (uint8_t *)malloc(valid_len);
    CHECK(bad != NULL, "malloc bad copy");
    memcpy(bad, valid_beam, valid_len);
    bad[0] = 'X';
    CHECK(beam_iff_parse(bad, valid_len, &mod) == BEAM_ERR_BAD_HEADER, "reject bad FOR1");

    /* 3. Bad BEAM form tag */
    memcpy(bad, valid_beam, valid_len);
    bad[8] = 'N';
    CHECK(beam_iff_parse(bad, valid_len, &mod) == BEAM_ERR_BAD_HEADER, "reject bad BEAM tag");

    /* 4. Form size mismatch / truncation */
    memcpy(bad, valid_beam, valid_len);
    bad[7] = (uint8_t)(bad[7] + 4U);
    CHECK(beam_iff_parse(bad, valid_len, &mod) != BEAM_OK, "reject mismatched form size");
    CHECK(beam_iff_parse(valid_beam, valid_len - 1U, &mod) != BEAM_OK, "reject truncated file");

    /* 5. Corrupt chunk length overflowing container */
    memcpy(bad, valid_beam, valid_len);
    bad[16] = 0x7F;
    bad[17] = 0xFF;
    bad[18] = 0xFF;
    bad[19] = 0xFF;
    CHECK(beam_iff_parse(bad, valid_len, &mod) == BEAM_ERR_TRUNCATED, "reject overflowing chunk");

    /* 6. Minimal IFF missing required chunks */
    const uint8_t empty_beam[] = { 'F', 'O', 'R', '1', 0, 0, 0, 4, 'B', 'E', 'A', 'M' };
    CHECK(beam_iff_parse(empty_beam, sizeof(empty_beam), &mod) == BEAM_ERR_BAD_CHUNK,
          "reject missing required chunks");

    /* 7. Unsupported Code instruction set != 0 */
    const uint8_t bad_iset[] = {
        'F', 'O', 'R', '1', 0, 0, 0, 76, 'B', 'E', 'A', 'M',
        'A', 't', 'U', '8', 0, 0, 0, 6, 0, 0, 0, 1, 1, 'm', 0, 0,
        'C', 'o', 'd', 'e', 0, 0, 0, 21, 0, 0, 0, 16, 0, 0, 0, 1, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0,
        'I', 'm', 'p', 'T', 0, 0, 0, 4, 0, 0, 0, 0,
        'E', 'x', 'p', 'T', 0, 0, 0, 4, 0, 0, 0, 0
    };
    CHECK(beam_iff_parse(bad_iset, sizeof(bad_iset), &mod) == BEAM_ERR_UNSUPPORTED,
          "reject non-zero instruction set");

    /* 8. Compressed LitT within cap with missing zlib payload rejected as truncated */
    const uint8_t comp_litt[] = {
        'F', 'O', 'R', '1', 0, 0, 0, 16, 'B', 'E', 'A', 'M',
        'L', 'i', 't', 'T', 0, 0, 0, 4, 0, 0, 0, 10
    };
    CHECK(beam_iff_parse(comp_litt, sizeof(comp_litt), &mod) == BEAM_ERR_TRUNCATED,
          "reject truncated compressed LitT");

    /* 8b. Compressed LitT exceeding inflate cap rejected as overflow */
    const uint8_t huge_litt[] = {
        'F', 'O', 'R', '1', 0, 0, 0, 16, 'B', 'E', 'A', 'M',
        'L', 'i', 't', 'T', 0, 0, 0, 4, 0x01, 0x00, 0x00, 0x00
    };
    CHECK(beam_iff_parse(huge_litt, sizeof(huge_litt), &mod) == BEAM_ERR_OVERFLOW,
          "reject oversized compressed LitT");

    /* 8c. Uncompressed LitT with bad ETF version rejected */
    const uint8_t bad_etf_litt[] = {
        'F', 'O', 'R', '1', 0, 0, 0, 28, 'B', 'E', 'A', 'M',
        'L', 'i', 't', 'T', 0, 0, 0, 14,
        0, 0, 0, 0,   /* uncompressed */
        0, 0, 0, 1,   /* 1 literal */
        0, 0, 0, 2,   /* length 2 */
        99, 0,        /* invalid ETF header != 131 */
        0, 0          /* 4-byte pad */
    };
    CHECK(beam_iff_parse(bad_etf_litt, sizeof(bad_etf_litt), &mod) == BEAM_ERR_BAD_CHUNK,
          "reject LitT with bad ETF version");

    /* 8d. Uncompressed LitT with zero-length entry rejected */
    const uint8_t zero_litt[] = {
        'F', 'O', 'R', '1', 0, 0, 0, 24, 'B', 'E', 'A', 'M',
        'L', 'i', 't', 'T', 0, 0, 0, 12,
        0, 0, 0, 0,
        0, 0, 0, 1,
        0, 0, 0, 0
    };
    CHECK(beam_iff_parse(zero_litt, sizeof(zero_litt), &mod) == BEAM_ERR_BAD_CHUNK,
          "reject LitT with zero-length entry");

    /* 8e. Duplicate LitT chunk rejected */
    const uint8_t dup_litt[] = {
        'F', 'O', 'R', '1', 0, 0, 0, 36, 'B', 'E', 'A', 'M',
        'L', 'i', 't', 'T', 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0,
        'L', 'i', 't', 'T', 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0
    };
    CHECK(beam_iff_parse(dup_litt, sizeof(dup_litt), &mod) == BEAM_ERR_BAD_CHUNK,
          "reject duplicate LitT chunk");

    /* 9. Missing int_code_end */
    const uint8_t no_end[] = {
        'F', 'O', 'R', '1', 0, 0, 0, 68, 'B', 'E', 'A', 'M',
        'A', 't', 'U', '8', 0, 0, 0, 6, 0, 0, 0, 1, 1, 'm', 0, 0,
        'C', 'o', 'd', 'e', 0, 0, 0, 22, 0, 0, 0, 16, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0x10, 0, 0,
        'I', 'm', 'p', 'T', 0, 0, 0, 4, 0, 0, 0, 0,
        'E', 'x', 'p', 'T', 0, 0, 0, 4, 0, 0, 0, 0
    };
    /* Adjust form_size = 4 + 16 + 32 + 12 + 12 = 76 */
    uint8_t no_end_fix[sizeof(no_end)];
    memcpy(no_end_fix, no_end, sizeof(no_end));
    no_end_fix[7] = (uint8_t)(sizeof(no_end) - 8U);
    CHECK(beam_iff_parse(no_end_fix, sizeof(no_end_fix), &mod) == BEAM_ERR_BAD_CODE,
          "reject Code chunk without int_code_end");

    /* 10. Unknown opcode rejected */
    uint8_t bad_op[sizeof(no_end)];
    memcpy(bad_op, no_end_fix, sizeof(no_end));
    bad_op[56] = 255U;
    CHECK(beam_iff_parse(bad_op, sizeof(bad_op), &mod) == BEAM_ERR_UNSUPPORTED,
          "reject unknown opcode");

    free(bad);
    printf("PASS: test_malformed_iff\n");
    return 0;
}

/* ========================================================================= */
/* Runtime fixture tests                                                     */
/* ========================================================================= */

static int test_ping_pong(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;

    beam_vm_init(&vm, aops, cops);
    uint32_t mod_idx = 0;
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load ping_pong.beam");

    beam_term_t root = 0;
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn ping_pong:main/0");

    beam_term_t reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run ping_pong");
    CHECK(reason == beam_make_atom(vm.a_normal), "ping_pong exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 13), "ping_pong returned {ok, 13}");
    CHECK(vm.stats.spawns == 2U, "ping_pong spawned 2 actors");
    CHECK(vm.stats.messages_sent >= 6U, "ping_pong exchanged >= 6 messages");

    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    printf("PASS: test_ping_pong (steps=%llu, msgs=%llu, arenas=%llu/%llu)\n",
           (unsigned long long)vm.stats.steps,
           (unsigned long long)vm.stats.messages_sent,
           (unsigned long long)actx.allocs,
           (unsigned long long)actx.frees);
    return 0;
}

static int test_selective_recv(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;

    /* 1. Out-of-order self-send mailbox preservation */
    beam_vm_init(&vm, aops, cops);
    uint32_t mod_idx = 0;
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load selective_recv.beam");
    beam_term_t root = 0;
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn selective_recv:main/0");
    beam_term_t reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run selective_recv:main/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "selective_recv exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1230),
          "selective_recv returned {ok, 1230}");
    CHECK(vm.procs[beam_pid_slot(root)]->mb_count == 0U, "mailbox drained cleanly");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Cross-process selective receive with wait/wakeup */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload selective_recv.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "cross_proc", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn selective_recv:cross_proc/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run selective_recv:cross_proc/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "cross_proc exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 9907),
          "cross_proc returned {ok, 9907}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_selective_recv\n");
    return 0;
}

static int test_supervision(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;

    /* 1. Supervisor catches crash ('EXIT' + 'DOWN'), respawns v2, succeeds */
    beam_vm_init(&vm, aops, cops);
    uint32_t mod_idx = 0;
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load supervision.beam");
    beam_term_t root = 0;
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn supervision:main/0");
    beam_term_t reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run supervision:main/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "supervisor exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 84),
          "supervisor returned {ok, 84}");
    CHECK(vm.stats.spawns == 3U, "spawned supervisor + v1 + v2");
    CHECK(vm.stats.exit_signals >= 2U, "delivered >= 2 EXIT signals");
    CHECK(vm.stats.down_messages >= 2U, "delivered >= 2 DOWN messages");
    uint64_t sup_exits = vm.stats.exit_signals;
    uint64_t sup_downs = vm.stats.down_messages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Non-trapping link crash propagation */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload supervision.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "link_crash", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn supervision:link_crash/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run supervision:link_crash/0");
    CHECK(beam_term_tag(reason) == BEAM_TT_ATOM, "link_crash reason is atom");
    uint8_t rlen = 0;
    const char *rname = beam_vm_atom_name(&vm, beam_get_atom(reason), &rlen);
    CHECK(rname != NULL && rlen == 4U && memcmp(rname, "boom", 4U) == 0,
          "link_crash propagated boom to parent");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_supervision (sup_exits=%llu, sup_downs=%llu, link_crash=boom)\n",
           (unsigned long long)sup_exits,
           (unsigned long long)sup_downs);
    return 0;
}

static int test_caps(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = {
        .granted = 1,
        .revoked = 0,
        .clock_ns = 12345ULL,
        .expected_hi = k_pal_hello_hi,
        .expected_lo = k_pal_hello_lo,
        .asset_size = k_pal_hello_size,
        .asset_data = k_pal_hello_bytes,
        .open_handle = 0,
        .log_len = 0U
    };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;

    /* 1. Granted capabilities succeed; ambient BIFs (os:cmd, file:open, gen_tcp:connect) denied */
    beam_vm_init(&vm, aops, cops);
    uint32_t mod_idx = 0;
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load caps.beam");
    beam_term_t root = 0;
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn caps:main/0");
    beam_term_t reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run caps:main/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "caps exited normal");
    CHECK(is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "verified"),
          "caps returned {ok, verified}");
    CHECK(vm.stats.cap_clock_calls == 1U, "clock_ns called once");
    CHECK(vm.stats.cap_random_calls == 1U, "random called once");
    CHECK(vm.stats.cap_pkg_bin_calls == 1U, "pkg_open_bin called once");
    CHECK(vm.stats.cap_pkg_read_calls == 1U, "pkg_read called once");
    CHECK(vm.stats.cap_pkg_close_calls == 1U, "pkg_close called once");
    CHECK(vm.stats.cap_denials == 3U, "3 ambient BIF calls denied");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Unknown package hash fails closed with cap_denied */
    cctx.expected_hi = k_pal_hello_hi ^ 1ULL;
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload caps.beam (unknown hash)");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn caps:main/0 (unknown hash)");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run caps:main/0 (unknown hash)");
    CHECK(reason == beam_make_atom(vm.a_cap_denied), "unknown hash exited cap_denied");
    CHECK(vm.stats.cap_denials == 1U, "cap_denials == 1 on unknown hash");
    CHECK(vm.stats.cap_pkg_bin_calls == 0U, "unknown hash did not increment pkg_bin_calls");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    cctx.expected_hi = k_pal_hello_hi;

    /* 3. Revoked/missing capabilities fail closed with cap_denied */
    cctx.granted = 0;
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn caps:main/0 (revoked)");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run caps:main/0 (revoked)");
    CHECK(reason == beam_make_atom(vm.a_cap_denied), "revoked cap exited cap_denied");
    CHECK(vm.stats.cap_denials == 1U, "cap_denials == 1 on revoked clock");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_caps (clock=1, rand=1, pkg_bin=1, read=1, close=1, ambient_denied=3, unknown_denied=1, revoked_denied=1)\n");
    return 0;
}

static int atom_eq_cstr(const beam_vm_t *vm, beam_term_t t, const char *expected) {
    if (beam_term_tag(t) != BEAM_TT_ATOM) {
        return 0;
    }
    uint8_t nlen = 0;
    const char *got = beam_vm_atom_name(vm, beam_get_atom(t), &nlen);
    return got != NULL && strlen(expected) == nlen && memcmp(got, expected, nlen) == 0;
}

static int check_mfa_tuple(const beam_vm_t *vm, const beam_term_t *buf, uint32_t words,
                           beam_term_t mfa, const char *m, const char *f, int64_t a) {
    uint32_t ar = 0;
    beam_term_t e0 = 0, e1 = 0, e2 = 0;
    if (beam_buf_tuple_arity(buf, words, mfa, &ar) != BEAM_OK || ar != 3U) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, mfa, 0U, &e0) != BEAM_OK ||
        beam_buf_tuple_elem(buf, words, mfa, 1U, &e1) != BEAM_OK ||
        beam_buf_tuple_elem(buf, words, mfa, 2U, &e2) != BEAM_OK) {
        return 0;
    }
    return atom_eq_cstr(vm, e0, m) && atom_eq_cstr(vm, e1, f) &&
           beam_term_tag(e2) == BEAM_TT_INT && beam_get_int(e2) == a;
}

static int test_w2_features(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = {
        .granted = 1,
        .revoked = 0,
        .clock_ns = 0ULL,
        .expected_hi = k_pal_hello_hi,
        .expected_lo = k_pal_hello_lo,
        .asset_size = k_pal_hello_size,
        .asset_data = k_pal_hello_bytes,
        .open_handle = 0,
        .log_len = 0U
    };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. LitT (z=4), select_val (atom/int/literal tuple), select_tuple_arity */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w2_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w2_features:main/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w2_features:main/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "w2_features:main exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1200),
          "w2_features:main returned {ok, 1200}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. func_info MFA stack trace delivered inside monitor 'DOWN' message */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w2_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "crash_trace", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w2_features:crash_trace/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w2_features:crash_trace/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "crash_trace supervisor exited normal");
    uint32_t rar = 0;
    beam_term_t r_tag = 0, r_stack = 0, f0 = 0, f0_tl = 0, f1 = 0, f1_tl = 0;
    CHECK(beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, res, &rar) == BEAM_OK && rar == 2U,
          "crash reason is 2-tuple");
    CHECK(beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "function_clause"), "crash tag is function_clause");
    CHECK(beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 1U, &r_stack) == BEAM_OK,
          "crash stack extracted");
    CHECK(beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_stack, &f0) == BEAM_OK &&
          beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, r_stack, &f0_tl) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, f0, "w2_features", "inner", 1),
          "stack frame 0 is {w2_features, inner, 1}");
    CHECK(beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, f0_tl, &f1) == BEAM_OK &&
          beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, f0_tl, &f1_tl) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, f1, "w2_features", "outer", 1) &&
          f1_tl == BEAM_TERM_NIL,
          "stack frame 1 is {w2_features, outer, 1}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. Full 128-bit binary hash rbt_cap:pkg_open_bin/1 (top bits set!) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w2_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "pkg_bin_ok", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w2_features:pkg_bin_ok/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w2_features:pkg_bin_ok/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "pkg_bin_ok exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, (int64_t)k_pal_hello_size),
          "pkg_bin_ok returned {ok, 15}");
    CHECK(vm.stats.cap_pkg_bin_calls == 1U, "cap_pkg_bin_calls == 1");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. Malformed 15-byte binary rejected with {badarg, [{w2_features, pkg_bin_bad_len, 0}]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w2_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "pkg_bin_bad_len", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w2_features:pkg_bin_bad_len/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w2_features:pkg_bin_bad_len/0");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "copy exit reason for pkg_bin_bad_len");
    CHECK(beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U,
          "pkg_bin_bad_len exit reason is 2-tuple");
    CHECK(beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "badarg"), "pkg_bin_bad_len tag is badarg");
    CHECK(beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_stack) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_stack, &f0) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, f0, "w2_features", "pkg_bin_bad_len", 0),
          "pkg_bin_bad_len stack frame is {w2_features, pkg_bin_bad_len, 0}");
    CHECK(vm.stats.cap_pkg_bin_calls == 0U, "malformed hash did not call pkg_open_asset");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w2_features (LitT, select_val, select_tuple_arity, func_info_trace, pkg_open_bin)\n");
    return 0;
}

static int test_gc_stress(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. Single actor allocates ~4,800+ words in a 512-word (3-page) arena */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load gc_stress.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn gc_stress:main/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run gc_stress:main/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "gc_stress:main exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 300),
          "gc_stress:main returned {ok, 300}");
    CHECK(vm.stats.gc_runs >= 5U, "gc ran multiple cycles");
    CHECK(vm.stats.gc_words_reclaimed >= 3000U, "gc reclaimed >= 3000 words");
    CHECK(actx.allocs == 1U, "single 3-page arena allocated (zero dynamic growth)");
    CHECK(vm.stats.heap_growths == 0U, "gc_stress never triggered dynamic arena growth");
    uint64_t gc_runs = vm.stats.gc_runs;
    uint64_t gc_reclaimed = vm.stats.gc_words_reclaimed;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Cross-process isolation under heavy GC */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload gc_stress.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "cross_proc", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn gc_stress:cross_proc/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run gc_stress:cross_proc/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "gc_stress:cross_proc exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 855),
          "gc_stress:cross_proc returned {ok, 855}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_gc_stress (gc_runs=%llu, reclaimed=%llu words, arena=1x3p)\n",
           (unsigned long long)gc_runs,
           (unsigned long long)gc_reclaimed);
    return 0;
}

static int build_litt_only_beam(uint8_t *dst, size_t dst_cap, uint32_t uncomp_size,
                                const uint8_t *zdata, size_t zlen, size_t *out_len) {
    size_t clen = 4U + zlen;
    size_t pad = (4U - (clen & 3U)) & 3U;
    size_t form_size = 4U + 8U + clen + pad;
    size_t total = 8U + form_size;
    if (total > dst_cap) {
        return -1;
    }
    memcpy(dst, "FOR1", 4U);
    dst[4] = (uint8_t)(form_size >> 24);
    dst[5] = (uint8_t)(form_size >> 16);
    dst[6] = (uint8_t)(form_size >> 8);
    dst[7] = (uint8_t)form_size;
    memcpy(dst + 8U, "BEAM", 4U);
    memcpy(dst + 12U, "LitT", 4U);
    dst[16] = (uint8_t)(clen >> 24);
    dst[17] = (uint8_t)(clen >> 16);
    dst[18] = (uint8_t)(clen >> 8);
    dst[19] = (uint8_t)clen;
    dst[20] = (uint8_t)(uncomp_size >> 24);
    dst[21] = (uint8_t)(uncomp_size >> 16);
    dst[22] = (uint8_t)(uncomp_size >> 8);
    dst[23] = (uint8_t)uncomp_size;
    if (zlen > 0U) {
        memcpy(dst + 24U, zdata, zlen);
    }
    if (pad > 0U) {
        memset(dst + 24U + zlen, 0, pad);
    }
    *out_len = total;
    return 0;
}

static int run_litt_mod(const uint8_t *beam, size_t len, const char *label) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, label);
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn zlib LitT main/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run zlib LitT main/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "zlib LitT exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 378),
          "zlib LitT returned {ok, 378}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    return 0;
}

static int test_w3_zlib_litt(const uint8_t *stored, size_t stored_len,
                             const uint8_t *fixed, size_t fixed_len,
                             const uint8_t *dyn, size_t dyn_len) {
    CHECK(run_litt_mod(stored, stored_len, "load w3_litt_stored.beam") == 0, "stored ok");
    CHECK(run_litt_mod(fixed, fixed_len, "load w3_litt_fixed.beam") == 0, "fixed ok");
    CHECK(run_litt_mod(dyn, dyn_len, "load w3_litt_dynamic.beam") == 0, "dynamic ok");

    /* Negative tests on RFC 1950/1951 inflate */
    static beam_module_t mod;
    uint8_t tmp[512];
    size_t tlen = 0U;

    /* 1. Corrupt Adler-32 checksum on dynamic-compressed module */
    uint8_t *bad = (uint8_t *)malloc(dyn_len);
    CHECK(bad != NULL, "malloc dyn copy");
    memcpy(bad, dyn, dyn_len);
    /* Locate LitT chunk and flip last byte of Adler-32 trailer. */
    size_t pos = 12U;
    int flipped = 0;
    while (pos + 8U <= dyn_len) {
        uint32_t clen = ((uint32_t)bad[pos + 4U] << 24) | ((uint32_t)bad[pos + 5U] << 16) |
                        ((uint32_t)bad[pos + 6U] << 8) | (uint32_t)bad[pos + 7U];
        if (memcmp(bad + pos, "LitT", 4U) == 0 && clen >= 8U) {
            bad[pos + 8U + clen - 1U] ^= 0xFFU;
            flipped = 1;
            break;
        }
        size_t pad = (4U - (clen & 3U)) & 3U;
        pos += 8U + clen + pad;
    }
    CHECK(flipped == 1, "found LitT chunk in w3_litt_dynamic");
    CHECK(beam_iff_parse(bad, dyn_len, &mod) == BEAM_ERR_CORRUPT,
          "reject corrupt Adler-32 checksum");
    free(bad);

    /* 2. Bad zlib header (FCHECK mod 31 != 0) */
    const uint8_t bad_hdr[] = { 0x78, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), 0U + 1U, bad_hdr, sizeof(bad_hdr), &tlen) == 0,
          "build bad_hdr");
    CHECK(beam_iff_parse(tmp, tlen, &mod) == BEAM_ERR_CORRUPT, "reject bad zlib header");

    /* 3. FDICT=1 preset dictionary unsupported */
    const uint8_t fdict_hdr[] = { 0x78, 0xBB, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), 1U, fdict_hdr, sizeof(fdict_hdr), &tlen) == 0,
          "build fdict_hdr");
    CHECK(beam_iff_parse(tmp, tlen, &mod) == BEAM_ERR_UNSUPPORTED, "reject FDICT=1");

    /* 4. Reserved DEFLATE block type btype=3 */
    const uint8_t bad_btype[] = { 0x78, 0x9C, 0x07, 0x00, 0x00, 0x00, 0x00, 0x01 };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), 1U, bad_btype, sizeof(bad_btype), &tlen) == 0,
          "build bad_btype");
    CHECK(beam_iff_parse(tmp, tlen, &mod) == BEAM_ERR_CORRUPT, "reject btype=3");

    /* 5. Back-reference distance exceeding output position (fixed Huffman: bfinal=1,btype=1,
     * length=3 [sym 257 = 0000001], dist=1 [sym 0 = 00000] on empty output!). */
    const uint8_t bad_dist[] = { 0x78, 0x9C, 0x03, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), 3U, bad_dist, sizeof(bad_dist), &tlen) == 0,
          "build bad_dist");
    CHECK(beam_iff_parse(tmp, tlen, &mod) == BEAM_ERR_CORRUPT,
          "reject invalid back-reference distance");

    /* 6. Decompression bomb: header claims uncomp_size=4, stored block actually emits 10 bytes */
    const uint8_t bomb_stored[] = {
        0x78, 0x01,
        0x01, 0x0A, 0x00, 0xF5, 0xFF,
        'A', 'A', 'A', 'A', 'A', 'A', 'A', 'A', 'A', 'A',
        0x00, 0x00, 0x00, 0x00
    };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), 4U, bomb_stored, sizeof(bomb_stored), &tlen) == 0,
          "build bomb_stored");
    CHECK(beam_iff_parse(tmp, tlen, &mod) == BEAM_ERR_OVERFLOW,
          "reject bomb stream exceeding declared uncomp_size");

    /* 7. Oversized stored block bomb exceeding BEAM_MAX_LITT_INFLATE_BYTES */
    const uint8_t huge_hdr[] = { 0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), BEAM_MAX_LITT_INFLATE_BYTES + 1U,
                               huge_hdr, sizeof(huge_hdr), &tlen) == 0, "build huge_hdr");
    CHECK(beam_iff_parse(tmp, tlen, &mod) == BEAM_ERR_OVERFLOW,
          "reject LitT exceeding 8 KiB inflate cap");

    /* 8. Trailing garbage byte before Adler-32 trailer */
    const uint8_t trailing[] = {
        0x78, 0x01,
        0x01, 0x04, 0x00, 0xFB, 0xFF,
        0x00, 0x00, 0x00, 0x00,
        0xDE, /* unexpected trailing byte */
        0x00, 0x04, 0x00, 0x01
    };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), 4U, trailing, sizeof(trailing), &tlen) == 0,
          "build trailing");
    CHECK(beam_iff_parse(tmp, tlen, &mod) == BEAM_ERR_CORRUPT,
          "reject trailing garbage byte before Adler-32");

    /* 9. Oversubscribed dynamic Huffman code-length table (btype=2):
     * hlit=0 (257), hdist=0 (1), hclen=0 (4), 4x 3-bit code length=1 -> oversubscribed! */
    const uint8_t bad_huff[] = {
        0x78, 0x9C,
        0x05, 0x00, 0x92, 0x24, 0x49,
        0x00, 0x00, 0x00, 0x01
    };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), 4U, bad_huff, sizeof(bad_huff), &tlen) == 0,
          "build bad_huff");
    CHECK(beam_iff_parse(tmp, tlen, &mod) == BEAM_ERR_CORRUPT,
          "reject oversubscribed dynamic Huffman tree");

    /* 10. Truncated compressed stream */
    const uint8_t trunc_z[] = { 0x78, 0x9C, 0x05, 0x00, 0x00, 0x00 };
    CHECK(build_litt_only_beam(tmp, sizeof(tmp), 16U, trunc_z, sizeof(trunc_z), &tlen) == 0,
          "build trunc_z");
    int trc = beam_iff_parse(tmp, tlen, &mod);
    CHECK(trc == BEAM_ERR_TRUNCATED || trc == BEAM_ERR_CORRUPT,
          "reject truncated DEFLATE stream");

    printf("PASS: test_w3_zlib_litt (stored, fixed, dynamic, 10 negative inflate tests)\n");
    return 0;
}

static int test_w3_features(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. swap, make_fun3/call_fun/call_fun2 + GC, bs_start_match2/3/4, bs_get_*, bs_match */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w3_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w3_features:main/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w3_features:main/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "w3_features:main exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1546),
          "w3_features:main returned {ok, 1546}");
    CHECK(vm.stats.gc_runs >= 2U, "closure GC survived multiple GC cycles");
    uint64_t gc_runs = vm.stats.gc_runs;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. call_fun arity mismatch -> {badarity, [{w3_features, bad_arity, 0}]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w3_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "bad_arity", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w3_features:bad_arity/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w3_features:bad_arity/0");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "copy exit reason for bad_arity");
    uint32_t rar = 0;
    beam_term_t r_tag = 0, r_stack = 0, f0 = 0;
    CHECK(beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "badarity") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_stack) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_stack, &f0) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, f0, "w3_features", "bad_arity", 0),
          "bad_arity exited {badarity, [{w3_features, bad_arity, 0}]}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. call_fun on non-fun -> {badfun, [{w3_features, bad_fun, 0}]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w3_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "bad_fun", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w3_features:bad_fun/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w3_features:bad_fun/0");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "copy exit reason for bad_fun");
    CHECK(beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "badfun") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_stack) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_stack, &f0) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, f0, "w3_features", "bad_fun", 0),
          "bad_fun exited {badfun, [{w3_features, bad_fun, 0}]}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w3_features (swap, closures+GC=%llu runs, badarity, badfun, bs_match)\n",
           (unsigned long long)gc_runs);
    return 0;
}

static int test_w4_features(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. get_hd/get_tl, trim/init_yregs, is_function/is_function2, bs_create_bin + bs_match round-trip */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w4_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w4_features:main/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w4_features:main/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "w4_features:main exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1467),
          "w4_features:main returned {ok, 1467}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Invalid UTF-8 surrogate (0xD800) rejected with {badarg, [{w4_features, bs_bad_utf8, 0}]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w4_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "bs_bad_utf8", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w4_features:bs_bad_utf8/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w4_features:bs_bad_utf8/0");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "copy exit reason for bs_bad_utf8");
    uint32_t rar = 0;
    beam_term_t r_tag = 0, r_stack = 0, f0 = 0;
    CHECK(beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "badarg") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_stack) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_stack, &f0) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, f0, "w4_features", "bs_bad_utf8", 0),
          "bs_bad_utf8 exited {badarg, [{w4_features, bs_bad_utf8, 0}]}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. Short binary slice jumps cleanly to fail label -> {ok, fail_ok} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w4_features.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "bs_short_bin", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w4_features:bs_short_bin/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w4_features:bs_short_bin/0");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "fail_ok"),
          "bs_short_bin returned {ok, fail_ok}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w4_features (get_hd/tl, trim/init_yregs, is_function/2, bs_create_bin)\n");
    return 0;
}

static int test_w4_arena_grow(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. Single growth step: 3p (512w) -> 4p (1024w) with 90 live elements (~720 words) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w4_arena_grow.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_ok", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w4_arena_grow:grow_ok/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w4_arena_grow:grow_ok/0");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 4005),
          "grow_ok returned {ok, 4005}");
    CHECK(vm.stats.heap_growths == 1U && vm.stats.heap_peak_pages == 4U,
          "grow_ok grew 3p -> 4p once");
    CHECK(vm.stats.heap_shrinks == 1U &&
          vm.procs[beam_pid_slot(root)]->arena_pages == BEAM_PROC_ARENA_PAGES,
          "grow_ok shrunk back to base 3p on exit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Multi-step growth: 3p (512w) -> 4p (1024w) -> 5p (1536w) with 160 live elements (~1280 words) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w4_arena_grow.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_multi", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w4_arena_grow:grow_multi/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w4_arena_grow:grow_multi/0");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 12720),
          "grow_multi returned {ok, 12720}");
    CHECK(vm.stats.heap_growths == 2U && vm.stats.heap_peak_pages == 5U,
          "grow_multi grew 3p -> 4p -> 5p");
    CHECK(vm.stats.heap_shrinks == 1U &&
          vm.procs[beam_pid_slot(root)]->arena_pages == BEAM_PROC_ARENA_PAGES,
          "grow_multi shrunk back to base 3p on exit");
    uint64_t multi_peak = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. Cap enforcement: 300 live elements (~2400w) exceeds 6p/2048w cap -> heap_limit */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w4_arena_grow.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "supervised_oom", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w4_arena_grow:supervised_oom/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w4_arena_grow:supervised_oom/0");
    CHECK(reason == beam_make_atom(vm.a_normal), "supervisor survived child heap_limit");
    uint32_t rar = 0;
    beam_term_t r_tag = 0, r_stack = 0, f0 = 0;
    CHECK(beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, res, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "heap_limit") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 1U, &r_stack) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_stack, &f0) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, f0, "w4_arena_grow", "build_live", 2),
          "child exited {heap_limit, [{w4_arena_grow, build_live, 2} | ...]}");
    CHECK(vm.stats.heap_limit_kills == 1U && vm.stats.heap_peak_pages == BEAM_MAX_PROC_PAGES,
          "heap_limit enforced strictly at BEAM_MAX_PROC_PAGES");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. Tightened capability cap (max_proc_pages = 3) rejects grow_ok cleanly with heap_limit */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_set_max_proc_pages(&vm, 2U) == BEAM_ERR_BAD_ARG, "reject cap < 3 pages");
    CHECK(beam_vm_set_max_proc_pages(&vm, BEAM_MAX_PROC_PAGES + 1U) == BEAM_ERR_BAD_ARG,
          "reject cap > BEAM_MAX_PROC_PAGES");
    CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "set cap = 3 pages");
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w4_arena_grow.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_ok", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn grow_ok with cap=3");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run grow_ok with cap=3");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "heap_limit"),
          "grow_ok terminated with heap_limit under 3-page cap");
    CHECK(vm.stats.heap_growths == 0U && vm.stats.heap_limit_kills == 1U,
          "zero growth attempted under 3-page cap");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w4_arena_grow (3p->4p, 3p->4p->%llup, shrink=3p, heap_limit, tight_cap=3p)\n",
           (unsigned long long)multi_peak);
    return 0;
}

static int test_w5_maps(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. Positive maps test: put_map_assoc, is_map, get_map_elements, MAP_EXT, atomic fail, GC */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w5_maps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn w5_maps:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run w5_maps:main");
    CHECK(reason == beam_make_atom(vm.a_normal), "w5_maps:main normal exit");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 279), "w5_maps:main returns {ok, 279}");
    CHECK(vm.stats.gc_runs >= 2U, "w5_maps:main survived multiple GC cycles");
    uint64_t gc_runs = vm.stats.gc_runs;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. badmap_put/0 crashes with {badmap, [{w5_maps, badmap_put, 0} | ...]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_maps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_put", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badmap_put");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badmap_put");
    uint32_t rar = 0;
    beam_term_t r_tag = 0, r_trace = 0, r_top = 0;
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "badmap") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_top) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, r_top, "w5_maps", "badmap_put", 0),
          "badmap_put trace");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. badmap_get/0 crashes with {badmap, [{w5_maps, badmap_get, 0} | ...]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_maps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_get", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badmap_get");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badmap_get");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "badmap") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_top) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, r_top, "w5_maps", "badmap_get", 0),
          "badmap_get trace");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. badmap_fail/0 jumps to Fail label on non-map */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_maps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_fail", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badmap_fail");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badmap_fail");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "caught"),
          "badmap_fail returned {ok, caught}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. map_grow/0 survives dynamic arena growth (3p -> 4p) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_maps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "map_grow", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn map_grow");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run map_grow");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 107) &&
          vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U,
          "map_grow survived arena growth and shrank on exit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 6. Negative test: put_map_assoc odd list rejected by IFF validator */
    {
        uint8_t *bad = (uint8_t *)malloc(len);
        CHECK(bad != NULL, "alloc bad w5_maps copy");
        memcpy(bad, beam, len);
        /* Locate Code chunk payload and mutate the first put_map_assoc Z_LIST count (6 -> 5). */
        size_t pos = 12U;
        int patched = 0;
        while (pos + 8U <= len) {
            uint32_t clen = ((uint32_t)bad[pos + 4U] << 24) | ((uint32_t)bad[pos + 5U] << 16) |
                            ((uint32_t)bad[pos + 6U] << 8)  | (uint32_t)bad[pos + 7U];
            if (memcmp(bad + pos, "Code", 4U) == 0) {
                size_t cstart = pos + 8U + 20U;
                size_t cend = pos + 8U + clen;
                for (size_t i = cstart; i + 7U < cend; i++) {
                    if (bad[i] == BEAM_OP_PUT_MAP_ASSOC && bad[i + 6U] == 0x17U && bad[i + 7U] == 0x60U) {
                        bad[i + 7U] = 0x50U; /* Z_LIST length 6 -> 5 (odd) */
                        patched = 1;
                        break;
                    }
                }
                break;
            }
            pos += 8U + clen + ((4U - (clen & 3U)) & 3U);
        }
        CHECK(patched == 1, "located put_map_assoc Z_LIST for odd-length test");
        static beam_module_t bad_mod;
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_OPERAND,
              "odd put_map_assoc list rejected by beam_iff_parse");
        free(bad);
    }

    /* 7. Buffer map helper API checks & tuple rejection */
    beam_term_t m_buf[16];
    uint32_t m_top = 0;
    m_buf[m_top++] = BEAM_HDR_MAP_MAGIC | 1ULL;
    m_buf[m_top++] = beam_make_int(1);
    m_buf[m_top++] = beam_make_int(99);
    beam_term_t m_term = beam_make_boxed(BEAM_TT_TUPLE, 0U);
    uint32_t msz = 0U;
    beam_term_t mv = 0;
    CHECK(beam_buf_map_size(m_buf, m_top, m_term, &msz) == BEAM_OK && msz == 1U, "beam_buf_map_size");
    CHECK(beam_buf_map_get(m_buf, m_top, m_term, beam_make_int(1), &mv) == BEAM_OK &&
          beam_get_int(mv) == 99, "beam_buf_map_get hit");
    CHECK(beam_buf_map_get(m_buf, m_top, m_term, beam_make_int(2), &mv) == BEAM_ERR_NO_FUNC,
          "beam_buf_map_get miss");
    CHECK(beam_buf_tuple_arity(m_buf, m_top, m_term, &msz) == BEAM_ERR_BAD_ARG,
          "map rejected by beam_buf_tuple_arity");

    printf("PASS: test_w5_maps (put_map_assoc, get_map_elements, is_map, MAP_EXT, badmap, GC=%llu, grow)\n",
           (unsigned long long)gc_runs);
    return 0;
}

static int is_error_atom_tuple(const beam_vm_t *vm, const beam_term_t *buf, uint32_t words,
                               beam_term_t res, const char *atom_name) {
    uint32_t ar = 0;
    beam_term_t e0 = 0, e1 = 0;
    if (beam_buf_tuple_arity(buf, words, res, &ar) != BEAM_OK || ar != 2U) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, res, 0U, &e0) != BEAM_OK ||
        beam_buf_tuple_elem(buf, words, res, 1U, &e1) != BEAM_OK) {
        return 0;
    }
    return e0 == beam_make_atom(vm->a_error) && atom_eq_cstr(vm, e1, atom_name);
}

static int test_w5_caps(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    host_cap_ctx_t cctx = {
        .granted = 1,
        .revoked = 0,
        .clock_ns = 0ULL,
        .expected_hi = k_pal_hello_hi,
        .expected_lo = k_pal_hello_lo,
        .asset_size = k_pal_hello_size,
        .asset_data = k_pal_hello_bytes,
        .open_handle = 0,
        .log_len = 0U
    };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
        mock_pkg_read, mock_pkg_close, mock_write_log,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. Streaming read, EOF, stale handle after close, binary & iodata log, bounds checks */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn w5_caps:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run w5_caps:main");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "verified"),
          "w5_caps:main returned {ok, verified}");
    CHECK(vm.stats.cap_pkg_bin_calls == 1U &&
          vm.stats.cap_pkg_read_calls == 3U &&
          vm.stats.cap_pkg_close_calls == 1U &&
          vm.stats.cap_log_calls == 2U,
          "w5_caps stats match");
    CHECK(cctx.log_len == 13U && memcmp(cctx.log_buf, "hellobeam w5\n", 13U) == 0,
          "captured log bytes match exact binary + iodata");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. smoke/0 passes (streaming pal-test hello.txt, EOF, stale=enoent, log) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "smoke", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn w5_caps:smoke");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run w5_caps:smoke");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "smoke_ok"),
          "w5_caps:smoke returned {ok, smoke_ok}");
    CHECK(vm.stats.cap_pkg_bin_calls == 1U &&
          vm.stats.cap_pkg_read_calls == 3U &&
          vm.stats.cap_pkg_close_calls == 1U &&
          vm.stats.cap_log_calls == 1U,
          "w5_caps:smoke stats match");
    CHECK(cctx.log_len == 24U && memcmp(cctx.log_buf + 13U, "beam w5 ok\n", 11U) == 0,
          "captured smoke log bytes match");
    beam_vm_reset(&vm);

    /* 3. Revoked capabilities return {error, revoked} cleanly without crashing */
    cctx.revoked = 1;
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "revoked_read", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn revoked_read");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_error_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "revoked") &&
          vm.stats.cap_denials == 1U, "revoked pkg_read returns {error, revoked}");
    beam_vm_reset(&vm);

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "revoked_close", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn revoked_close");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_error_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "revoked") &&
          vm.stats.cap_denials == 1U, "revoked pkg_close returns {error, revoked}");
    beam_vm_reset(&vm);

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "revoked_log", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn revoked_log");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_error_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "revoked") &&
          vm.stats.cap_denials == 1U, "revoked log returns {error, revoked}");
    beam_vm_reset(&vm);

    /* 4. Missing callbacks (NULL) fail closed with {error, cap_denied} without crashing */
    beam_cap_ops_t null_caps = { 0 };
    beam_vm_init(&vm, aops, null_caps);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "revoked_read", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn null_read");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_error_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "cap_denied") &&
          vm.stats.cap_denials == 1U, "missing pkg_read returns {error, cap_denied}");
    beam_vm_reset(&vm);

    beam_vm_init(&vm, aops, null_caps);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "revoked_close", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn null_close");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_error_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "cap_denied") &&
          vm.stats.cap_denials == 1U, "missing pkg_close returns {error, cap_denied}");
    beam_vm_reset(&vm);

    beam_vm_init(&vm, aops, null_caps);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "revoked_log", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn null_log");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_error_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "cap_denied") &&
          vm.stats.cap_denials == 1U, "missing log returns {error, cap_denied}");
    beam_vm_reset(&vm);

    /* 5. Type errors crash cleanly with badarg + MFA trace */
    cctx.revoked = 0;
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_read", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badarg_read");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badarg_read");
    uint32_t rar = 0;
    beam_term_t r_tag = 0, r_trace = 0, r_top = 0;
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "badarg") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_top) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, r_top, "w5_caps", "badarg_read", 0),
          "badarg_read trace");
    beam_vm_reset(&vm);

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w5_caps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_log", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badarg_log");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badarg_log");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "badarg") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_top) == BEAM_OK &&
          check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, r_top, "w5_caps", "badarg_log", 0),
          "badarg_log trace");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w5_caps (pkg_read, pkg_close, stale=enoent, log binary/iodata, revoked, missing, badarg)\n");
    return 0;
}

static int check_detail_crash(const beam_vm_t *vm, const beam_term_t *buf, uint32_t words,
                              beam_term_t reason, const char *tag_name,
                              const char *mod_name, const char *fun_name, int64_t arity,
                              beam_term_t *out_detail) {
    uint32_t rar = 0U, dar = 0U;
    beam_term_t r_pair = 0, r_tag = 0, r_detail = 0, r_trace = 0, r_top = 0;
    if (beam_buf_tuple_arity(buf, words, reason, &rar) != BEAM_OK || rar != 2U) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, reason, 0U, &r_pair) != BEAM_OK ||
        beam_buf_tuple_arity(buf, words, r_pair, &dar) != BEAM_OK || dar != 2U ||
        beam_buf_tuple_elem(buf, words, r_pair, 0U, &r_tag) != BEAM_OK ||
        !atom_eq_cstr(vm, r_tag, tag_name) ||
        beam_buf_tuple_elem(buf, words, r_pair, 1U, &r_detail) != BEAM_OK) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, reason, 1U, &r_trace) != BEAM_OK ||
        beam_buf_list_hd(buf, words, r_trace, &r_top) != BEAM_OK ||
        !check_mfa_tuple(vm, buf, words, r_top, mod_name, fun_name, arity)) {
        return 0;
    }
    if (out_detail != NULL) {
        *out_detail = r_detail;
    }
    return 1;
}

static int find_code_chunk(uint8_t *img, size_t len, size_t *out_cstart, size_t *out_cend) {
    size_t pos = 12U;
    while (pos + 8U <= len) {
        uint32_t clen = ((uint32_t)img[pos + 4U] << 24) | ((uint32_t)img[pos + 5U] << 16) |
                        ((uint32_t)img[pos + 6U] << 8)  | (uint32_t)img[pos + 7U];
        if (memcmp(img + pos, "Code", 4U) == 0) {
            *out_cstart = pos + 8U + 20U;
            *out_cend = pos + 8U + clen;
            return 1;
        }
        pos += 8U + clen + ((4U - (clen & 3U)) & 3U);
    }
    return 0;
}

static int test_w6_maps(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = { 0 };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0, detail = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. main/0: put_map_exact, has_map_fields, immutability, maps BIFs, GC survival */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w6_maps.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn w6_maps:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run w6_maps:main");
    CHECK(reason == beam_make_atom(vm.a_normal), "w6_maps:main exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 434), "w6_maps:main returned {ok, 434}");
    CHECK(vm.stats.gc_runs >= 2U, "w6_maps:main survived multiple GC cycles");
    uint64_t gc_runs = vm.stats.gc_runs;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. badkey_exact/0: {{badkey, missing}, [{w6_maps, badkey_exact, 0} | ...]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badkey_exact", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badkey_exact");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badkey_exact");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badkey",
                             "w6_maps", "badkey_exact", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "missing"),
          "badkey_exact {{badkey, missing}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. badkey_exact_boxed/0: {{badkey, {no, 9}}, [{w6_maps, badkey_exact_boxed, 0} | ...]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badkey_exact_boxed", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badkey_exact_boxed");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badkey_exact_boxed");
    uint32_t kar = 0U;
    beam_term_t ke0 = 0, ke1 = 0;
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badkey",
                             "w6_maps", "badkey_exact_boxed", 0, &detail) &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, detail, &kar) == BEAM_OK && kar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, detail, 0U, &ke0) == BEAM_OK &&
          atom_eq_cstr(&vm, ke0, "no") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, detail, 1U, &ke1) == BEAM_OK &&
          beam_term_tag(ke1) == BEAM_TT_INT && beam_get_int(ke1) == 9,
          "badkey_exact_boxed {{badkey, {no, 9}}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. badmap_exact/0: {{badmap, 42}, [{w6_maps, badmap_exact, 0} | ...]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_exact", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badmap_exact");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badmap_exact");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w6_maps", "badmap_exact", 0, &detail) &&
          beam_term_tag(detail) == BEAM_TT_INT && beam_get_int(detail) == 42,
          "badmap_exact {{badmap, 42}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. badkey_get/0: {{badkey, nope}, [{w6_maps, badkey_get, 0} | ...]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badkey_get", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badkey_get");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badkey_get");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badkey",
                             "w6_maps", "badkey_get", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "nope"),
          "badkey_get {{badkey, nope}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 6. badmap_get/0: {{badmap, not_a_map}, Trace} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_get", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badmap_get");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badmap_get");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w6_maps", "badmap_get", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "not_a_map"),
          "badmap_get {{badmap, not_a_map}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 7. badmap_is_key/0: {{badmap, {1, 2}}, Trace} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_is_key", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badmap_is_key");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badmap_is_key");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w6_maps", "badmap_is_key", 0, &detail) &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, detail, &kar) == BEAM_OK && kar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, detail, 0U, &ke0) == BEAM_OK &&
          beam_get_int(ke0) == 1 &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, detail, 1U, &ke1) == BEAM_OK &&
          beam_get_int(ke1) == 2,
          "badmap_is_key {{badmap, {1, 2}}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 8. badmap_put/0: {{badmap, 99}, Trace} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_put", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badmap_put");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badmap_put");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w6_maps", "badmap_put", 0, &detail) &&
          beam_term_tag(detail) == BEAM_TT_INT && beam_get_int(detail) == 99,
          "badmap_put {{badmap, 99}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 9. badmap_size/0: {{badmap, bad}, Trace} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_size", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn badmap_size");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run badmap_size");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w6_maps", "badmap_size", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "bad"),
          "badmap_size {{badmap, bad}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 10. maps_unknown/0: fail closed with cap_denied */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "maps_unknown", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn maps_unknown");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run maps_unknown");
    CHECK(reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
          "maps:unknown/0 denied with cap_denied");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 11. map_grow/0: survives dynamic arena growth (3p -> 4p) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "map_grow", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn map_grow");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run map_grow");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 149) &&
          vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U,
          "w6 map_grow survived arena growth and shrank on exit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 12. put_gcbif3_gc/0: maps:put/3 via gc_bif3 with live=0 survives GC/growth */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w6_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "put_gcbif3_gc", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn put_gcbif3_gc");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run put_gcbif3_gc");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 42) &&
          vm.stats.gc_runs >= 1U,
          "put_gcbif3_gc survived gc_bif3 live=0 path with GC");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 13. Negative IFF validator tests for put_map_exact (155) and has_map_fields (158) */
    {
        uint8_t *bad = (uint8_t *)malloc(len);
        CHECK(bad != NULL, "alloc bad w6_maps copy");
        static beam_module_t bad_mod;
        size_t cstart = 0, cend = 0;

        /* 13a. put_map_exact odd Z_LIST (6 -> 5) */
        memcpy(bad, beam, len);
        int patched = 0;
        CHECK(find_code_chunk(bad, len, &cstart, &cend), "find Code chunk");
        for (size_t i = cstart; i + 8U < cend; i++) {
            if (bad[i] == BEAM_OP_PUT_MAP_EXACT && bad[i + 1U] == 0x0DU &&
                bad[i + 2U] == 0x63U && bad[i + 6U] == 0x17U && bad[i + 7U] == 0x60U) {
                bad[i + 7U] = 0x50U;
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located put_map_exact Z_LIST(6)");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_OPERAND,
              "odd put_map_exact list rejected");

        /* 13b. put_map_exact invalid Src tag (label F instead of Y/X/literal) */
        memcpy(bad, beam, len);
        patched = 0;
        for (size_t i = cstart; i + 8U < cend; i++) {
            if (bad[i] == BEAM_OP_PUT_MAP_EXACT && bad[i + 1U] == 0x0DU &&
                bad[i + 2U] == 0x63U && bad[i + 6U] == 0x17U && bad[i + 7U] == 0x60U) {
                bad[i + 3U] = 0x15U; /* F(1) in Src operand */
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located put_map_exact Src operand");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_OPERAND,
              "invalid put_map_exact Src tag rejected");

        /* 13c. put_map_exact invalid Dst tag (integer I instead of X/Y) */
        memcpy(bad, beam, len);
        patched = 0;
        for (size_t i = cstart; i + 8U < cend; i++) {
            if (bad[i] == BEAM_OP_PUT_MAP_EXACT && bad[i + 1U] == 0x0DU &&
                bad[i + 2U] == 0x63U && bad[i + 6U] == 0x17U && bad[i + 7U] == 0x60U) {
                bad[i + 4U] = 0x11U; /* I(1) in Dst operand */
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located put_map_exact Dst operand");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_OPERAND,
              "invalid put_map_exact Dst tag rejected");

        /* 13d. put_map_exact invalid Live tag (X reg instead of U) */
        memcpy(bad, beam, len);
        patched = 0;
        for (size_t i = cstart; i + 8U < cend; i++) {
            if (bad[i] == BEAM_OP_PUT_MAP_EXACT && bad[i + 1U] == 0x0DU &&
                bad[i + 2U] == 0x63U && bad[i + 6U] == 0x17U && bad[i + 7U] == 0x60U) {
                bad[i + 5U] = 0x13U; /* X(1) in Live operand */
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located put_map_exact Live operand");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_OPERAND,
              "invalid put_map_exact Live tag rejected");

        /* 13e. put_map_exact out-of-range Fail label (99 -> 255) */
        memcpy(bad, beam, len);
        patched = 0;
        for (size_t i = cstart; i + 8U < cend; i++) {
            if (bad[i] == BEAM_OP_PUT_MAP_EXACT && bad[i + 1U] == 0x0DU &&
                bad[i + 2U] == 0x63U && bad[i + 6U] == 0x17U && bad[i + 7U] == 0x60U) {
                bad[i + 2U] = 0xFFU; /* F(255) > lbl_count */
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located put_map_exact Fail=99");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_LABEL,
              "out-of-range put_map_exact Fail label rejected");

        /* 13f. has_map_fields out-of-range Fail label (99 -> 255) */
        memcpy(bad, beam, len);
        patched = 0;
        for (size_t i = cstart; i + 5U < cend; i++) {
            /* has_map_fields(99, Y(0), [a, {k,1}]): F(99) is 2 bytes: 0x0D 0x63 */
            if (bad[i] == BEAM_OP_HAS_MAP_FIELDS && bad[i + 1U] == 0x0DU && bad[i + 2U] == 0x63U) {
                bad[i + 2U] = 0xFFU; /* F(255) > lbl_count */
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located has_map_fields Fail=99");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_LABEL,
              "out-of-range has_map_fields Fail label rejected");

        /* 13g. has_map_fields with Fail=0 rejected */
        memcpy(bad, beam, len);
        patched = 0;
        for (size_t i = cstart; i + 5U < cend; i++) {
            if (bad[i] == BEAM_OP_HAS_MAP_FIELDS && bad[i + 1U] == 0x0DU && bad[i + 2U] == 0x63U) {
                bad[i + 2U] = 0x00U; /* F(0) invalid for has_map_fields */
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located has_map_fields Fail=99 for zero patch");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_LABEL,
              "has_map_fields Fail=0 rejected");

        /* 13h. has_map_fields with empty Z_LIST (2 -> 0) rejected */
        memcpy(bad, beam, len);
        patched = 0;
        for (size_t i = cstart; i + 6U < cend; i++) {
            if (bad[i] == BEAM_OP_HAS_MAP_FIELDS && bad[i + 1U] == 0x0DU &&
                bad[i + 4U] == 0x17U && bad[i + 5U] == 0x20U) {
                bad[i + 5U] = 0x00U; /* Z_LIST count 2 -> 0 */
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located has_map_fields Z_LIST(2)");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_OPERAND,
              "empty has_map_fields key list rejected");

        /* 13i. has_map_fields with invalid key operand (F tag in key list) rejected */
        memcpy(bad, beam, len);
        patched = 0;
        for (size_t i = cstart; i + 7U < cend; i++) {
            if (bad[i] == BEAM_OP_HAS_MAP_FIELDS && bad[i + 1U] == 0x0DU &&
                bad[i + 4U] == 0x17U && bad[i + 5U] == 0x20U) {
                bad[i + 6U] = 0x15U; /* F(1) in key list */
                patched = 1;
                break;
            }
        }
        CHECK(patched == 1, "located has_map_fields key operand");
        CHECK(beam_iff_parse(bad, len, &bad_mod) == BEAM_ERR_BAD_OPERAND,
              "invalid has_map_fields key tag rejected");

        free(bad);
    }

    printf("PASS: test_w6_maps (put_map_exact, has_map_fields, maps:{get,is_key,put,size}, badkey/badmap, GC=%llu, grow, IFF)\n",
           (unsigned long long)gc_runs);
    return 0;
}

static int check_crash_reason_mfa(const beam_vm_t *vm, const beam_term_t *buf, uint32_t words,
                                  beam_term_t reason, const char *tag_name,
                                  const char *mod_name, const char *fun_name, int64_t arity) {
    uint32_t rar = 0U;
    beam_term_t r_tag = 0, r_trace = 0, r_top = 0;
    if (beam_buf_tuple_arity(buf, words, reason, &rar) != BEAM_OK || rar != 2U) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, reason, 0U, &r_tag) != BEAM_OK ||
        !atom_eq_cstr(vm, r_tag, tag_name)) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, reason, 1U, &r_trace) != BEAM_OK ||
        beam_buf_list_hd(buf, words, r_trace, &r_top) != BEAM_OK ||
        !check_mfa_tuple(vm, buf, words, r_top, mod_name, fun_name, arity)) {
        return 0;
    }
    return 1;
}

static int test_w7_maps_stdlib(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    uint32_t mod_idx = 0U;
    beam_term_t root = 0, reason = 0, res = 0, detail = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];

    /* 1. main/0: find/2, remove/2, keys/1, values/1, merge/2 on heap + z=4 literal maps,
     * immutability, empty fast paths, GC survival. */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w7_maps_stdlib.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w7_maps_stdlib:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w7_maps_stdlib:main");
    CHECK(reason == beam_make_atom(vm.a_normal), "w7_maps_stdlib:main exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 522),
          "w7_maps_stdlib:main returned {ok, 522}");
    CHECK(vm.stats.gc_runs >= 2U, "w7_maps_stdlib:main survived multiple GC cycles");
    uint64_t gc_runs = vm.stats.gc_runs;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. badmap_find/0: {{badmap, 42}, [{w7_maps_stdlib, badmap_find, 0} | ...]} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_find", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_find");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_find");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w7_maps_stdlib", "badmap_find", 0, &detail) &&
          beam_term_tag(detail) == BEAM_TT_INT && beam_get_int(detail) == 42,
          "badmap_find {{badmap, 42}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. badmap_remove/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_remove", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_remove");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_remove");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w7_maps_stdlib", "badmap_remove", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "nope"),
          "badmap_remove {{badmap, nope}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. badmap_keys/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_keys", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_keys");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_keys");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w7_maps_stdlib", "badmap_keys", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "not_map"),
          "badmap_keys {{badmap, not_map}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. badmap_values/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_values", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_values");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_values");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w7_maps_stdlib", "badmap_values", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "bad_v"),
          "badmap_values {{badmap, bad_v}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 6. badmap_merge1/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_merge1", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_merge1");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_merge1");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w7_maps_stdlib", "badmap_merge1", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "left_bad"),
          "badmap_merge1 {{badmap, left_bad}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 7. badmap_merge2/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_merge2", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_merge2");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_merge2");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w7_maps_stdlib", "badmap_merge2", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "right_bad"),
          "badmap_merge2 {{badmap, right_bad}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 8. maps_unknown/0: fail closed with cap_denied */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "maps_unknown", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn maps_unknown");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run maps_unknown");
    CHECK(reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
          "maps:unknown_w7/0 denied with cap_denied");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 9. merge_overflow/0: 20 + 13 = 33 > BEAM_MAP_MAX_PAIRS (32) -> {system_limit, Trace} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "merge_overflow", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn merge_overflow");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run merge_overflow");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "system_limit",
                                 "w7_maps_stdlib", "merge_overflow", 0),
          "merge_overflow {system_limit, [{w7_maps_stdlib, merge_overflow, 0} | ...]}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 10. merge_exact_32/0: 20+12=32 exact cap and 20+20 (12 overlap)=28 succeed */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "merge_exact_32", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn merge_exact_32");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run merge_exact_32");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 60),
          "merge_exact_32 returned {ok, 60}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 11. map_grow/0: dynamic arena growth (3p -> 4p) + shrink on exit */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "map_grow", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn map_grow");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run map_grow");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 193) &&
          vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U,
          "w7 map_grow survived 3p->4p growth and shrank on exit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 12. gcbif_gc/0: gc_bif1/gc_bif2 live=0 stack-root path under GC/growth */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w7_maps_stdlib");
    CHECK(beam_vm_spawn(&vm, mod_idx, "gcbif_gc", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn gcbif_gc");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run gcbif_gc");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 77) &&
          vm.stats.gc_runs >= 1U,
          "w7 gcbif_gc survived gc_bif1/gc_bif2 live=0 path");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w7_maps_stdlib (maps:{find,remove,keys,values,merge}, badmap, system_limit, cap_denied, GC=%llu, grow)\n",
           (unsigned long long)gc_runs);
    return 0;
}

static int test_w9_maps_extra(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    uint32_t mod_idx = 0U;
    beam_term_t root = 0, reason = 0, res = 0, detail = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];

    /* 1. main/0: to_list/1, from_list/1, take/2, get/3 on heap + z=4 literals,
     * immutability, duplicates (last wins), round-trip, GC survival. */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w9_maps_extra.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w9_maps_extra:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w9_maps_extra:main");
    CHECK(reason == beam_make_atom(vm.a_normal), "w9_maps_extra:main exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 690),
          "w9_maps_extra:main returned {ok, 690}");
    CHECK(vm.stats.gc_runs >= 2U, "w9_maps_extra:main survived multiple GC cycles");
    uint64_t gc_runs = vm.stats.gc_runs;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. badmap_to_list/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_to_list", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_to_list");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_to_list");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w9_maps_extra", "badmap_to_list", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "bad_tl"),
          "badmap_to_list {{badmap, bad_tl}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. badmap_take/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_take", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_take");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_take");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w9_maps_extra", "badmap_take", 0, &detail) &&
          beam_term_tag(detail) == BEAM_TT_INT && beam_get_int(detail) == 77,
          "badmap_take {{badmap, 77}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. badmap_get3/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_get3", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn badmap_get3");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run badmap_get3");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badmap",
                             "w9_maps_extra", "badmap_get3", 0, &detail) &&
          atom_eq_cstr(&vm, detail, "bad_g3"),
          "badmap_get3 {{badmap, bad_g3}, Trace}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5-10. {badarg, Trace} for maps:from_list/1 */
    const char *badarg_funs[] = {
        "badarg_from_list_nonlist",
        "badarg_from_list_improper",
        "badarg_from_list_elem1",
        "badarg_from_list_elem3",
        "badarg_from_list_map_elem",
        "badarg_from_list_ovf_bad",
    };
    for (size_t i = 0; i < sizeof(badarg_funs) / sizeof(badarg_funs[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, badarg_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn badarg_from_list case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run badarg_from_list case");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w9_maps_extra", badarg_funs[i], 0),
              "from_list badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 11. from_list_overflow/0: 33 unique pairs -> {system_limit, Trace} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "from_list_overflow", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn from_list_overflow");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run from_list_overflow");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "system_limit",
                                 "w9_maps_extra", "from_list_overflow", 0),
          "from_list_overflow {system_limit, [{w9_maps_extra, from_list_overflow, 0} | ...]}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 12. from_list_exact_32_dups/0: 32 unique + 3 duplicates -> {ok, 32} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "from_list_exact_32_dups", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn from_list_exact_32_dups");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run from_list_exact_32_dups");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 32),
          "from_list_exact_32_dups returned {ok, 32}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 13. maps_unknown/0: fail closed with cap_denied */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "maps_unknown", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn maps_unknown");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run maps_unknown");
    CHECK(reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
          "maps:unknown_w9/0 denied with cap_denied");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 14. map_grow/0: dynamic arena growth (3p -> 4p) + shrink on exit */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "map_grow", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn map_grow");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run map_grow");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 241) &&
          vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U,
          "w9 map_grow survived 3p->4p growth and shrank on exit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 15. gcbif_gc/0: gc_bif1/gc_bif2/gc_bif3 live=0 stack-root path */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w9_maps_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "gcbif_gc", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn gcbif_gc");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run gcbif_gc");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 88) &&
          vm.stats.gc_runs >= 1U,
          "w9 gcbif_gc survived gc_bif1/gc_bif2/gc_bif3 live=0 path");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w9_maps_extra (maps:{to_list,from_list,take,get/3}, badmap, badarg, system_limit, cap_denied, GC=%llu, grow)\n",
           (unsigned long long)gc_runs);
    return 0;
}

static int test_w10_maps_lists(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    uint32_t mod_idx = 0U;
    beam_term_t root = 0, reason = 0, res = 0, detail = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];

    /* 1. main/0: maps:{update/3,with/2,without/2}, lists:{reverse/1,reverse/2,member/2,keyfind/3}
     * on heap + z=4 literals, immutability, early-match improper tails, GC survival. */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w10_maps_lists.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w10_maps_lists:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w10_maps_lists:main");
    CHECK(reason == beam_make_atom(vm.a_normal), "w10_maps_lists:main exited normal");
    CHECK(is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 932),
          "w10_maps_lists:main returned {ok, 932}");
    CHECK(vm.stats.gc_runs >= 1U, "w10_maps_lists:main survived GC cycle");
    uint64_t gc_runs = vm.stats.gc_runs;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2-5. {badmap, M} and {badkey, K} traces */
    struct {
        const char *fun;
        const char *tag;
        const char *detail_atom;
    } detail_cases[] = {
        { "badmap_update",  "badmap", "bad_u" },
        { "badkey_update",  "badkey", "missing_u" },
        { "badmap_with",    "badmap", "bad_w" },
        { "badmap_without", "badmap", "bad_wo" },
    };
    for (size_t i = 0; i < sizeof(detail_cases) / sizeof(detail_cases[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w10_maps_lists");
        CHECK(beam_vm_spawn(&vm, mod_idx, detail_cases[i].fun, 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w10 detail case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w10 detail case");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_detail_crash(&vm, buf, BEAM_MSG_MAX_WORDS, reason, detail_cases[i].tag,
                                 "w10_maps_lists", detail_cases[i].fun, 0, &detail) &&
              atom_eq_cstr(&vm, detail, detail_cases[i].detail_atom),
              "w10 detail crash trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 6-21. {badarg, Trace} cases for maps:{with,without}/2 and lists:* */
    const char *badarg_funs[] = {
        "badarg_with_improper",
        "badarg_with_empty_improper",
        "badarg_with_nonlist",
        "badarg_without_improper",
        "badarg_without_empty_improper",
        "badarg_without_nonlist",
        "badarg_rev1_nonlist",
        "badarg_rev1_improper",
        "badarg_rev2_improper",
        "badarg_member_nonlist",
        "badarg_member_improper",
        "badarg_keyfind_pos0",
        "badarg_keyfind_pos_neg",
        "badarg_keyfind_pos_atom",
        "badarg_keyfind_improper",
        "badarg_keyfind_nonlist",
    };
    for (size_t i = 0; i < sizeof(badarg_funs) / sizeof(badarg_funs[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w10_maps_lists");
        CHECK(beam_vm_spawn(&vm, mod_idx, badarg_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w10 badarg case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w10 badarg case");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w10_maps_lists", badarg_funs[i], 0),
              "w10 badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 22-23. Unknown maps:* and lists:* fail closed with cap_denied */
    const char *denied_funs[] = { "maps_unknown", "lists_unknown" };
    for (size_t i = 0; i < sizeof(denied_funs) / sizeof(denied_funs[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w10_maps_lists");
        CHECK(beam_vm_spawn(&vm, mod_idx, denied_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w10 denied case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w10 denied case");
        CHECK(reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "unknown maps/lists denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 24. grow_test/0: dynamic arena growth (3p -> 4p) + exit shrink */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w10_maps_lists");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_test", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn grow_test");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run grow_test");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 111) &&
          vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U,
          "w10 grow_test survived 3p->4p growth and shrank on exit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 25. gcbif_gc/0: gc_bif1/2/3 live=0 stack-root path */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w10_maps_lists");
    CHECK(beam_vm_spawn(&vm, mod_idx, "gcbif_gc", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn gcbif_gc");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run gcbif_gc");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 72) &&
          vm.stats.gc_runs >= 1U,
          "w10 gcbif_gc survived gc_bif1/2/3 live=0 path");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w10_maps_lists (maps:{update,with,without}, lists:{reverse/1,reverse/2,member,keyfind}, badmap, badkey, badarg, cap_denied, GC=%llu, grow)\n",
           (unsigned long long)gc_runs);
    return 0;
}

static int test_w11_lists_extra(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    uint32_t mod_idx = 0U;
    beam_term_t root = 0, reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];

    /* 1. main/0: keymember/3, keyreplace/4, keystore/4, append/2, flatten/1 + GC */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w11_lists_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w11_lists_extra:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w11_lists_extra:main");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 351),
          "w11_lists_extra:main returned {ok, 351}");
    uint64_t gc_runs = vm.stats.gc_runs;
    CHECK(gc_runs >= 1U, "w11_lists_extra:main exercised Cheney GC");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. {badarg, Trace} cases across all Wave 11 lists:* BIFs */
    const char *badarg_funs[] = {
        "badarg_keymember_pos0",
        "badarg_keymember_pos_neg",
        "badarg_keymember_pos_atom",
        "badarg_keymember_nonlist",
        "badarg_keymember_improper",
        "badarg_keyreplace_pos0",
        "badarg_keyreplace_pos_neg",
        "badarg_keyreplace_pos_atom",
        "badarg_keyreplace_nontuple",
        "badarg_keyreplace_nonlist",
        "badarg_keyreplace_improper",
        "badarg_keyreplace_imp_after",
        "badarg_keystore_pos0",
        "badarg_keystore_pos_neg",
        "badarg_keystore_pos_atom",
        "badarg_keystore_nontuple",
        "badarg_keystore_nonlist",
        "badarg_keystore_improper",
        "badarg_keystore_imp_after",
        "badarg_append_nonlist",
        "badarg_append_improper",
        "badarg_flatten_nonlist",
        "badarg_flatten_improper_top",
        "badarg_flatten_improper_nested",
        "badarg_flatten_depth_overflow",
    };
    for (size_t i = 0; i < sizeof(badarg_funs) / sizeof(badarg_funs[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w11_lists_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, badarg_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w11 badarg case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w11 badarg case");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w11_lists_extra", badarg_funs[i], 0),
              "w11 badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 3. flatten_depth_ok/0: depth == BEAM_COPY_MAX_DEPTH succeeds */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w11_lists_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "flatten_depth_ok", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn flatten_depth_ok");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run flatten_depth_ok");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 42),
          "w11 flatten_depth_ok returned {ok, 42}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. flatten_exp_dag/0: exponential DAG exceeding max heap yields {heap_limit, Trace} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w11_lists_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "flatten_exp_dag", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn flatten_exp_dag");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run flatten_exp_dag");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                 "w11_lists_extra", "flatten_exp_dag", 0) &&
          vm.stats.heap_limit_kills == 1U,
          "w11 flatten_exp_dag failed with heap_limit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5-6. Crafted heap cycles (tail cycle [1|self] and head cycle [self]) -> {badarg, Trace} */
    for (int mode = 0; mode < 2; mode++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w11_lists_extra");
        beam_term_t arg = beam_make_int(1);
        CHECK(beam_vm_spawn(&vm, mod_idx, "flatten_arg", 1U, &arg, NULL, 0U, &root) == BEAM_OK,
              "spawn flatten_arg");
        uint32_t slot = beam_pid_slot(root);
        beam_proc_t *p = vm.procs[slot];
        CHECK(p != NULL && p->heap_cap >= 2U, "valid proc heap for cycle injection");
        beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
        if (mode == 0) {
            p->heap[0] = beam_make_int(1);
            p->heap[1] = cyc; /* tail cycle [1 | self] */
        } else {
            p->heap[0] = cyc; /* head cycle [self] */
            p->heap[1] = BEAM_TERM_NIL;
        }
        p->heap_top = 2U;
        p->x[0] = cyc;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run forged cycle flatten");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w11_lists_extra", "flatten_arg", 1),
              "forged cycle rejected with badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. Unknown lists:* still fails closed with cap_denied */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w11_lists_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "lists_unknown", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w11 lists_unknown");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w11 lists_unknown");
    CHECK(reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
          "unknown lists:* denied with cap_denied");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 8. grow_test/0: dynamic arena growth (3p -> 4p) + exit shrink */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w11_lists_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_test", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w11 grow_test");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w11 grow_test");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 186) &&
          vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U,
          "w11 grow_test survived 3p->4p growth and shrank on exit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w11_lists_extra (lists:{keymember,keyreplace,keystore,append,flatten}, badarg, cycles, depth, heap_limit, cap_denied, GC=%llu, grow)\n",
           (unsigned long long)gc_runs);
    return 0;
}

static int test_w12_lists_hof(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    uint32_t mod_idx = 0U;
    beam_term_t root = 0, reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];

    /* 1. main/0: map/2, filter/2, foldl/3, heap+literal, nested, boxed env, GC survival */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w12_lists_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w12_lists_hof:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w12_lists_hof:main");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1451),
          "w12_lists_hof:main returned {ok, 1451}");
    uint64_t gc_runs = vm.stats.gc_runs;
    CHECK(gc_runs >= 1U, "w12_lists_hof:main exercised Cheney GC inside closure");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. preempt_main/0: concurrent actor interleaves mid-foldl via reduction preemption */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w12_lists_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "preempt_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w12_lists_hof:preempt_main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w12_lists_hof:preempt_main");
    uint32_t ar = 0U;
    beam_term_t e0 = 0, e1 = 0, p0 = 0, p1 = 0;
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, res, &ar) == BEAM_OK && ar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 0U, &e0) == BEAM_OK &&
          e0 == beam_make_atom(vm.a_ok) &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 1U, &e1) == BEAM_OK &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, e1, &ar) == BEAM_OK && ar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, e1, 0U, &p0) == BEAM_OK &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, e1, 1U, &p1) == BEAM_OK &&
          beam_term_tag(p0) == BEAM_TT_INT && beam_get_int(p0) == 5050 &&
          beam_term_tag(p1) == BEAM_TT_INT && beam_get_int(p1) == 123,
          "w12 preempt_main returned {ok, {5050, 123}}");
    uint64_t preempt_yields = vm.stats.yields;
    CHECK(preempt_yields >= 8U, "w12 preempt_main yielded multiple times mid-foldl");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. grow_test/0: 160-element map + foldl -> 3p->4p->5p arena growth + exit shrink */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w12_lists_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_test", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w12_lists_hof:grow_test");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w12_lists_hof:grow_test");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 14480) &&
          vm.stats.heap_growths >= 2U && vm.stats.heap_shrinks == 1U,
          "w12 grow_test survived 3p->4p->5p growth and shrank on exit");
    uint64_t peak_pages = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. tail_map/0: call_ext_only with BEAM_CP_SENTINEL returns [2, 4, 6, 8] */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w12_lists_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "tail_map", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w12_lists_hof:tail_map");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w12_lists_hof:tail_map");
    CHECK(reason == beam_make_atom(vm.a_normal), "w12 tail_map exited normal");
    beam_term_t cur = res;
    int tail_ok = 1;
    const int64_t exp_tail[4] = { 2, 4, 6, 8 };
    for (int i = 0; i < 4; i++) {
        beam_term_t hd = 0, tl = 0;
        if (beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, cur, &hd) != BEAM_OK ||
            beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, cur, &tl) != BEAM_OK ||
            beam_term_tag(hd) != BEAM_TT_INT || beam_get_int(hd) != exp_tail[i]) {
            tail_ok = 0;
            break;
        }
        cur = tl;
    }
    CHECK(tail_ok && cur == BEAM_TERM_NIL, "w12 tail_map returned [2, 4, 6, 8]");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. fun_crash/0: erlang:error(boom) inside lists:map/2 preserves {lists,map,2} frame */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w12_lists_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "fun_crash", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w12_lists_hof:fun_crash");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w12_lists_hof:fun_crash");
    beam_term_t r_tag = 0, r_trace = 0, f0 = 0, f1 = 0, m = 0, fn = 0, fa = 0;
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
          atom_eq_cstr(&vm, r_tag, "boom") &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
          beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_trace) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f1) == BEAM_OK &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 0U, &m) == BEAM_OK &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 1U, &fn) == BEAM_OK &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 2U, &fa) == BEAM_OK &&
          atom_eq_cstr(&vm, m, "lists") &&
          atom_eq_cstr(&vm, fn, "map") &&
          beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2,
          "w12 fun_crash has boom reason and {lists, map, 2} frame");
    (void)f0;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 6. badfilter_case_clause/0 & badfilter_case_clause_tuple/0 */
    for (int mode = 0; mode < 2; mode++) {
        const char *fname = (mode == 0) ? "badfilter_case_clause" : "badfilter_case_clause_tuple";
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w12_lists_hof");
        CHECK(beam_vm_spawn(&vm, mod_idx, fname, 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w12 badfilter case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w12 badfilter case");
        beam_term_t d0 = 0, d1 = 0;
        int ok = (beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
                  beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
                  beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, r_tag, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 0U, &d0) == BEAM_OK &&
                  atom_eq_cstr(&vm, d0, "case_clause") &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 1U, &d1) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
                  beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 0U, &m) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 1U, &fn) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 2U, &fa) == BEAM_OK &&
                  atom_eq_cstr(&vm, m, "lists") &&
                  atom_eq_cstr(&vm, fn, "filter") &&
                  beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2);
        if (ok && mode == 0) {
            ok = (beam_term_tag(d1) == BEAM_TT_INT && beam_get_int(d1) == 1);
        } else if (ok && mode == 1) {
            beam_term_t t0 = 0, t1 = 0;
            ok = (beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, d1, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, d1, 0U, &t0) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, d1, 1U, &t1) == BEAM_OK &&
                  atom_eq_cstr(&vm, t0, "nope") &&
                  beam_term_tag(t1) == BEAM_TT_INT && beam_get_int(t1) == 7);
        }
        CHECK(ok, "w12 badfilter raised {{case_clause, Got}, [{lists, filter, 2}, ...]}");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. All 16 {badarg, Trace} cases across map/2, filter/2, foldl/3 */
    const char *badarg_funs[] = {
        "badarg_map_nonfun",
        "badarg_map_nonfun_empty",
        "badarg_map_badarity",
        "badarg_map_badarity_empty",
        "badarg_map_nonlist",
        "badarg_map_improper",
        "badarg_filter_nonfun",
        "badarg_filter_badarity",
        "badarg_filter_badarity_empty",
        "badarg_filter_nonlist",
        "badarg_filter_improper",
        "badarg_foldl_nonfun",
        "badarg_foldl_badarity",
        "badarg_foldl_badarity_empty",
        "badarg_foldl_nonlist",
        "badarg_foldl_improper",
    };
    for (size_t i = 0; i < sizeof(badarg_funs) / sizeof(badarg_funs[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w12_lists_hof");
        CHECK(beam_vm_spawn(&vm, mod_idx, badarg_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w12 badarg case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w12 badarg case");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w12_lists_hof", badarg_funs[i], 0),
              "w12 badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. Forged tail cycles [1 | self] rejected cleanly for map/2, filter/2, foldl/3 */
    const char *cyc_funs[3] = { "map_arg", "filter_arg", "foldl_arg" };
    for (int i = 0; i < 3; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w12_lists_hof");
        beam_term_t arg = beam_make_int(1);
        CHECK(beam_vm_spawn(&vm, mod_idx, cyc_funs[i], 1U, &arg, NULL, 0U, &root) == BEAM_OK,
              "spawn w12 cycle case");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        CHECK(p != NULL && p->heap_cap >= 2U, "valid proc heap for cycle injection");
        beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[0] = beam_make_int(1);
        p->heap[1] = cyc;
        p->heap_top = 2U;
        p->x[0] = cyc;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w12 forged cycle");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w12_lists_hof", cyc_funs[i], 1),
              "w12 forged cycle rejected with badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. Unknown lists:unknown_w12/2 still fails closed with cap_denied */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w12_lists_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "lists_unknown", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w12 lists_unknown");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w12 lists_unknown");
    CHECK(reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
          "unknown lists:unknown_w12/2 denied with cap_denied");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w12_lists_hof (lists:{map,filter,foldl}, nested, env+GC=%llu, preempt yields=%llu, grow peak=%llup, badarg/case_clause, cycles, cap_denied)\n",
           (unsigned long long)gc_runs,
           (unsigned long long)preempt_yields,
           (unsigned long long)peak_pages);
    return 0;
}

static int test_w13_lists_hof2(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    uint32_t mod_idx = 0U;
    beam_term_t root = 0, reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];

    /* 1. main/0: foldr/3, any/2, all/2, foreach/2 happy paths, order & short-circuit */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w13_lists_hof2:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w13_lists_hof2:main");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 6215),
          "w13_lists_hof2:main returned {ok, 6215}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. preempt_main/0: concurrent actor interleaves mid foreach/foldr */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "preempt_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w13_lists_hof2:preempt_main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w13_lists_hof2:preempt_main");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 120),
          "w13 preempt_main returned {ok, 120}");
    uint64_t preempt_yields = vm.stats.yields;
    CHECK(preempt_yields >= 2U, "w13 preempt_main yielded mid foreach/foldr");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. grow_test/0: foldr reversing 80 tagged tuples across dynamic arena growth */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_test", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w13_lists_hof2:grow_test");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w13_lists_hof2:grow_test");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 3240) &&
          vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U,
          "w13 grow_test survived arena growth and shrank on exit");
    uint64_t peak_pages = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. foreach_gc_test/0: 16 elems with GC churn, verified FIFO mailbox order */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "foreach_gc_test", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w13_lists_hof2:foreach_gc_test");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w13_lists_hof2:foreach_gc_test");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 136),
          "w13 foreach_gc_test returned {ok, 136}");
    uint64_t gc_runs = vm.stats.gc_runs;
    CHECK(gc_runs >= 1U, "w13 foreach_gc_test exercised Cheney GC inside foreach");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. Tail-position HOF calls (BEAM_CP_SENTINEL), including short-circuit */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "tail_foldr", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          beam_term_tag(res) == BEAM_TT_INT && beam_get_int(res) == 4321,
          "w13 tail_foldr returned 4321");
    beam_vm_reset(&vm);

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "tail_any", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          res == beam_make_atom(vm.a_true),
          "w13 tail_any short-circuited to true");
    beam_vm_reset(&vm);

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "tail_all", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          res == beam_make_atom(vm.a_false),
          "w13 tail_all short-circuited to false");
    beam_vm_reset(&vm);

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "tail_foreach", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          res == beam_make_atom(vm.a_ok),
          "w13 tail_foreach returned ok");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 6. Closure crash stack traces preserve {lists, HOF, Arity} */
    const struct {
        const char *entry;
        const char *hof_name;
        int64_t hof_arity;
    } crash_cases[] = {
        { "fun_crash_foldr", "foldr", 3 },
        { "fun_crash_any", "any", 2 },
        { "fun_crash_all", "all", 2 },
        { "fun_crash_foreach", "foreach", 2 },
    };
    for (size_t i = 0; i < sizeof(crash_cases) / sizeof(crash_cases[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
        CHECK(beam_vm_spawn(&vm, mod_idx, crash_cases[i].entry, 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w13 fun_crash");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w13 fun_crash");
        uint32_t ar = 0U;
        beam_term_t r_trace = 0, f0 = 0, f1 = 0, m = 0, fn = 0, fa = 0;
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f1) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 0U, &m) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 1U, &fn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 2U, &fa) == BEAM_OK &&
              atom_eq_cstr(&vm, m, "lists") &&
              atom_eq_cstr(&vm, fn, crash_cases[i].hof_name) &&
              beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == crash_cases[i].hof_arity,
              "w13 fun_crash preserved {lists, HOF, Arity} frame");
        (void)f0;
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. Non-boolean predicate returns raise {{case_clause, Got}, [{lists, any|all, 2}, ...]} */
    const struct {
        const char *entry;
        const char *hof_name;
        int is_tuple;
        int64_t val;
    } cc_cases[] = {
        { "badany_case_clause", "any", 0, 1 },
        { "badall_case_clause", "all", 1, 9 },
        { "badany_single_case_clause", "any", 0, 42 },
        { "badall_single_case_clause", "all", 0, 42 },
    };
    for (size_t i = 0; i < sizeof(cc_cases) / sizeof(cc_cases[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
        CHECK(beam_vm_spawn(&vm, mod_idx, cc_cases[i].entry, 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w13 case_clause");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w13 case_clause");
        uint32_t ar = 0U;
        beam_term_t r_tag = 0, d0 = 0, d1 = 0, r_trace = 0, f0 = 0, m = 0, fn = 0, fa = 0;
        int ok = (beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
                  beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
                  beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, r_tag, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 0U, &d0) == BEAM_OK &&
                  atom_eq_cstr(&vm, d0, "case_clause") &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 1U, &d1) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
                  beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 0U, &m) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 1U, &fn) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 2U, &fa) == BEAM_OK &&
                  atom_eq_cstr(&vm, m, "lists") &&
                  atom_eq_cstr(&vm, fn, cc_cases[i].hof_name) &&
                  beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2);
        if (ok && !cc_cases[i].is_tuple) {
            ok = (beam_term_tag(d1) == BEAM_TT_INT && beam_get_int(d1) == cc_cases[i].val);
        } else if (ok && cc_cases[i].is_tuple) {
            beam_term_t t0 = 0, t1 = 0;
            ok = (beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, d1, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, d1, 0U, &t0) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, d1, 1U, &t1) == BEAM_OK &&
                  atom_eq_cstr(&vm, t0, "nope") &&
                  beam_term_tag(t1) == BEAM_TT_INT && beam_get_int(t1) == cc_cases[i].val);
        }
        CHECK(ok, "w13 non-boolean predicate raised {{case_clause, Got}, [{lists, any|all, 2}, ...]}");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. All 14 {badarg, Trace} cases across foldr/3, any/2, all/2, foreach/2 */
    const char *badarg_funs[] = {
        "badarg_foldr_nonfun",
        "badarg_foldr_badarity",
        "badarg_foldr_badarity_empty",
        "badarg_foldr_nonlist",
        "badarg_foldr_improper",
        "badarg_any_nonfun",
        "badarg_any_badarity",
        "badarg_any_improper",
        "badarg_all_nonfun",
        "badarg_all_badarity",
        "badarg_all_improper",
        "badarg_foreach_nonfun",
        "badarg_foreach_badarity",
        "badarg_foreach_improper",
    };
    for (size_t i = 0; i < sizeof(badarg_funs) / sizeof(badarg_funs[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
        CHECK(beam_vm_spawn(&vm, mod_idx, badarg_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w13 badarg case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w13 badarg case");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w13_lists_hof2", badarg_funs[i], 0),
              "w13 badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. lists:foldr/3 reversing large list under tight 3-page cap -> {heap_limit, Trace} */
    beam_vm_init(&vm, aops, cops);
    beam_vm_set_max_proc_pages(&vm, 3U);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
    CHECK(beam_vm_spawn(&vm, mod_idx, "lists_foldr_heap_limit", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w13 lists_foldr_heap_limit");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w13 lists_foldr_heap_limit");
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                 "w13_lists_hof2", "lists_foldr_heap_limit", 0) &&
          vm.stats.heap_limit_kills == 1U,
          "w13 lists:foldr/3 heap_limit enforced cleanly");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 10. Unknown arities lists:foldr/2 and lists:any/3 fail closed with cap_denied */
    const char *unk_funs[2] = { "lists_unknown_foldr2", "lists_unknown_any3" };
    for (int i = 0; i < 2; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w13_lists_hof2");
        CHECK(beam_vm_spawn(&vm, mod_idx, unk_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w13 lists_unknown");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w13 lists_unknown");
        CHECK(reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "unknown lists:* denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w13_lists_hof2 (lists:{foldr,any,all,foreach}, order+short-circuit, GC=%llu, preempt yields=%llu, grow peak=%llup, badarg/case_clause/heap_limit, cap_denied)\n",
           (unsigned long long)gc_runs,
           (unsigned long long)preempt_yields,
           (unsigned long long)peak_pages);
    return 0;
}

static int find_atom_term(const beam_vm_t *vm, const char *name, beam_term_t *out) {
    for (uint32_t i = 1U; i <= vm->atom_count; i++) {
        if (atom_eq_cstr(vm, beam_make_atom(i), name)) {
            *out = beam_make_atom(i);
            return 1;
        }
    }
    return 0;
}

static int test_w14_maps_hof(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    beam_vm_t vm;
    uint32_t mod_idx = 0;
    beam_term_t root = 0, reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];

    /* 1. Core correctness: maps:{fold/3, map/2, filter/2}, env, nested, 32-pair, pipeline */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w14_maps_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w14_maps_hof:main/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run w14_maps_hof:main/0");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 2514),
          "w14_maps_hof:main/0 returns {ok, 2514}");
    uint64_t main_gc = vm.stats.gc_runs;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Tail-call returns (call_ext_only with sentinel CP) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "tail_fold", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn tail_fold");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run tail_fold");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          beam_term_tag(res) == BEAM_TT_INT && beam_get_int(res) == 160,
          "tail_fold returns 160");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "tail_map", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn tail_map");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run tail_map");
    uint32_t msz = 0;
    beam_term_t mval = BEAM_TERM_NIL, ka = BEAM_TERM_NIL, kb = BEAM_TERM_NIL;
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          find_atom_term(&vm, "a", &ka) && find_atom_term(&vm, "b", &kb) &&
          beam_buf_map_size(buf, BEAM_MSG_MAX_WORDS, res, &msz) == BEAM_OK && msz == 2U &&
          beam_buf_map_get(buf, BEAM_MSG_MAX_WORDS, res, ka, &mval) == BEAM_OK &&
          beam_term_tag(mval) == BEAM_TT_INT && beam_get_int(mval) == 2 &&
          beam_buf_map_get(buf, BEAM_MSG_MAX_WORDS, res, kb, &mval) == BEAM_OK &&
          beam_term_tag(mval) == BEAM_TT_INT && beam_get_int(mval) == 4,
          "tail_map returns #{a => 2, b => 4}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "tail_filter", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn tail_filter");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run tail_filter");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          find_atom_term(&vm, "b", &kb) &&
          beam_buf_map_size(buf, BEAM_MSG_MAX_WORDS, res, &msz) == BEAM_OK && msz == 1U &&
          beam_buf_map_get(buf, BEAM_MSG_MAX_WORDS, res, kb, &mval) == BEAM_OK &&
          beam_term_tag(mval) == BEAM_TT_INT && beam_get_int(mval) == 2,
          "tail_filter returns #{b => 2}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. Reduction preemption with peer actor during maps:fold/3 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "preempt_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn preempt_main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run preempt_main");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          beam_term_tag(res) == BEAM_TT_INT && beam_get_int(res) == 136 &&
          vm.stats.yields >= 2U,
          "preempt_main finishes with yields >= 2");
    uint64_t preempt_yields = vm.stats.yields;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. Dynamic arena growth + Cheney GC during maps:{map,filter,fold} */
    uint64_t gc_runs = main_gc;
    uint64_t peak_pages = 0;
    const char *grow_funs[3] = { "grow_map_test", "grow_filter_test", "grow_fold_test" };
    int64_t grow_expect[3] = { 98, 272, 528 };
    for (int i = 0; i < 3; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
        CHECK(beam_vm_spawn(&vm, mod_idx, grow_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w14 grow test");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w14 grow test");
        CHECK(reason == beam_make_atom(vm.a_normal) &&
              beam_term_tag(res) == BEAM_TT_INT && beam_get_int(res) == grow_expect[i],
              "w14 grow test result");
        if (i == 0) {
            CHECK(vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U,
                  "w14 grow_map_test triggered dynamic arena growth and shrank on exit");
        }
        gc_runs += vm.stats.gc_runs;
        if (vm.stats.heap_peak_pages > peak_pages) {
            peak_pages = vm.stats.heap_peak_pages;
        }
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    CHECK(gc_runs > 0U, "w14 maps HOFs exercised Cheney GC");

    /* 5. Closure crashes preserve synthesized {maps, HOF, Arity} frame */
    const struct {
        const char *entry;
        const char *hof;
        int64_t arity;
    } crash_cases[3] = {
        { "fun_crash_fold",   "fold",   3 },
        { "fun_crash_map",    "map",    2 },
        { "fun_crash_filter", "filter", 2 },
    };
    for (int i = 0; i < 3; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
        CHECK(beam_vm_spawn(&vm, mod_idx, crash_cases[i].entry, 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w14 fun_crash");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w14 fun_crash");
        uint32_t ar = 0U;
        beam_term_t r_trace = 0, f0 = 0, f1 = 0, f2 = 0;
        beam_term_t m = 0, fn = 0, fa = 0, em = 0, efn = 0, efa = 0;
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f1) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f2) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 0U, &m) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 1U, &fn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 2U, &fa) == BEAM_OK &&
              atom_eq_cstr(&vm, m, "maps") &&
              atom_eq_cstr(&vm, fn, crash_cases[i].hof) &&
              beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == crash_cases[i].arity &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f2, 0U, &em) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f2, 1U, &efn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f2, 2U, &efa) == BEAM_OK &&
              atom_eq_cstr(&vm, em, "w14_maps_hof") &&
              atom_eq_cstr(&vm, efn, crash_cases[i].entry) &&
              beam_term_tag(efa) == BEAM_TT_INT && beam_get_int(efa) == 0,
              "w14 closure crash stacktrace preserves {maps, HOF, Arity}");
        (void)f0;
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 6. Non-boolean predicate in maps:filter/2 -> {{case_clause, Got}, [{maps, filter, 2}, ...]} */
    const struct {
        const char *entry;
        int is_tuple;
        int64_t val;
    } cc_cases[2] = {
        { "badfilter_case_clause",        1, 9 },
        { "badfilter_single_case_clause", 0, 42 },
    };
    for (int i = 0; i < 2; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
        CHECK(beam_vm_spawn(&vm, mod_idx, cc_cases[i].entry, 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w14 case_clause");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w14 case_clause");
        uint32_t ar = 0U;
        beam_term_t r_tag = 0, d0 = 0, d1 = 0, r_trace = 0, f0 = 0, m = 0, fn = 0, fa = 0;
        int ok = (beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
                  beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
                  beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, r_tag, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 0U, &d0) == BEAM_OK &&
                  atom_eq_cstr(&vm, d0, "case_clause") &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 1U, &d1) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
                  beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 0U, &m) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 1U, &fn) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 2U, &fa) == BEAM_OK &&
                  atom_eq_cstr(&vm, m, "maps") &&
                  atom_eq_cstr(&vm, fn, "filter") &&
                  beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2);
        if (ok && !cc_cases[i].is_tuple) {
            ok = (beam_term_tag(d1) == BEAM_TT_INT && beam_get_int(d1) == cc_cases[i].val);
        } else if (ok && cc_cases[i].is_tuple) {
            beam_term_t t0 = 0, t1 = 0;
            ok = (beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, d1, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, d1, 0U, &t0) == BEAM_OK &&
                  atom_eq_cstr(&vm, t0, "nope") &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, d1, 1U, &t1) == BEAM_OK &&
                  beam_term_tag(t1) == BEAM_TT_INT && beam_get_int(t1) == cc_cases[i].val);
        }
        CHECK(ok, "w14 badfilter raises {{case_clause, Got}, [{maps, filter, 2}, ...]}");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. {badmap, M} on non-map argument */
    const char *badmap_funs[3] = { "badmap_fold", "badmap_map", "badmap_filter" };
    for (int i = 0; i < 3; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
        CHECK(beam_vm_spawn(&vm, mod_idx, badmap_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w14 badmap");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w14 badmap");
        uint32_t ar = 0U;
        beam_term_t r_tag = 0, d0 = 0, d1 = 0, r_trace = 0, f0 = 0, em = 0, efn = 0, efa = 0;
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, r_tag, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 0U, &d0) == BEAM_OK &&
              atom_eq_cstr(&vm, d0, "badmap") &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 1U, &d1) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 0U, &em) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 1U, &efn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 2U, &efa) == BEAM_OK &&
              atom_eq_cstr(&vm, em, "w14_maps_hof") &&
              atom_eq_cstr(&vm, efn, badmap_funs[i]) &&
              beam_term_tag(efa) == BEAM_TT_INT && beam_get_int(efa) == 0,
              "w14 badmap raises {{badmap, M}, Trace}");
        (void)d1;
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. {badarg, Trace} cases (non-fun, wrong arity, non-fun+non-map order, !allow_tail_call) */
    const char *badarg_funs[] = {
        "badarg_fold_nonfun",
        "badarg_fold_badarity",
        "badarg_fold_badarity_empty",
        "badarg_fold_nonfun_nonmap",
        "badarg_map_nonfun",
        "badarg_map_badarity",
        "badarg_map_badarity_empty",
        "badarg_filter_nonfun",
        "badarg_filter_badarity",
        "badarg_filter_badarity_empty",
        "badarg_fold_nontail",
        "badarg_map_nontail",
        "badarg_filter_nontail",
    };
    for (size_t i = 0; i < sizeof(badarg_funs) / sizeof(badarg_funs[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
        CHECK(beam_vm_spawn(&vm, mod_idx, badarg_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w14 badarg case");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w14 badarg case");
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w14_maps_hof", badarg_funs[i], 0),
              "w14 badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. maps:map/2 under tight 3-page cap -> {heap_limit, Trace} */
    beam_vm_init(&vm, aops, cops);
    beam_vm_set_max_proc_pages(&vm, 3U);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
    CHECK(beam_vm_spawn(&vm, mod_idx, "maps_fold_heap_limit", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn maps_fold_heap_limit");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
          "run maps_fold_heap_limit");
    uint32_t hl_ar = 0U;
    beam_term_t hl_trace = 0, hl_f1 = 0, hl_m = 0, hl_fn = 0, hl_fa = 0;
    CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                 "w14_maps_hof", "f_big_map", 2) &&
          beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &hl_ar) == BEAM_OK && hl_ar == 2U &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &hl_trace) == BEAM_OK &&
          beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, hl_trace, &hl_trace) == BEAM_OK &&
          beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, hl_trace, &hl_f1) == BEAM_OK &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, hl_f1, 0U, &hl_m) == BEAM_OK &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, hl_f1, 1U, &hl_fn) == BEAM_OK &&
          beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, hl_f1, 2U, &hl_fa) == BEAM_OK &&
          atom_eq_cstr(&vm, hl_m, "maps") &&
          atom_eq_cstr(&vm, hl_fn, "map") &&
          beam_term_tag(hl_fa) == BEAM_TT_INT && beam_get_int(hl_fa) == 2 &&
          vm.stats.heap_limit_kills == 1U,
          "w14 maps:map/2 heap_limit enforced cleanly");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 10. Unknown maps:* arities fail closed with cap_denied */
    const char *unk_funs[3] = {
        "maps_unknown_fold2",
        "maps_unknown_map3",
        "maps_unknown_filter1",
    };
    for (int i = 0; i < 3; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w14_maps_hof");
        CHECK(beam_vm_spawn(&vm, mod_idx, unk_funs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w14 maps_unknown");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w14 maps_unknown");
        CHECK(reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "unknown maps:* denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w14_maps_hof (maps:{fold,map,filter}, env+nested+pipeline, 32-pair, GC=%llu, preempt yields=%llu, grow peak=%llup, badmap/badarg/case_clause/nontail/heap_limit, cap_denied)\n",
           (unsigned long long)gc_runs,
           (unsigned long long)preempt_yields,
           (unsigned long long)peak_pages);
    return 0;
}

static int test_w15_hof_extra(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    static beam_vm_t vm;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    beam_term_t reason = 0, res = 0, root = 0;
    uint32_t mod_idx = 0;

    /* 1. main/0 covers erlang:length/1, lists:{flatmap/2,partition/2}, maps:{foreach/2,filtermap/2} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w15_hof_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w15_hof_extra:main/0");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1507),
          "w15_hof_extra:main/0 returned {ok, 1507}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Direct erlang:length/1 zero-alloc + cyclic cons cell rejection */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        beam_term_t init_list = BEAM_TERM_NIL;
        CHECK(beam_vm_spawn(&vm, mod_idx, "len_only", 1U, &init_list, NULL, 0U, &root) == BEAM_OK,
              "spawn len_only/1");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t off = p->heap_top;
        CHECK(p->heap_cap - off >= 6U, "space for 3-elem list");
        p->heap[off + 0U] = beam_make_int(10);
        p->heap[off + 1U] = beam_make_boxed(BEAM_TT_LIST, off + 2U);
        p->heap[off + 2U] = beam_make_int(20);
        p->heap[off + 3U] = beam_make_boxed(BEAM_TT_LIST, off + 4U);
        p->heap[off + 4U] = beam_make_int(30);
        p->heap[off + 5U] = BEAM_TERM_NIL;
        p->heap_top = off + 6U;
        p->x[0] = beam_make_boxed(BEAM_TT_LIST, off);
        uint32_t top_before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              beam_term_tag(res) == BEAM_TT_INT && beam_get_int(res) == 3 &&
              p->heap_top == top_before,
              "erlang:length/1 returns 3 with zero heap allocation");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* Cyclic list: cons cell whose tail points to itself -> {badarg, Trace} */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "len_only", 1U, &init_list, NULL, 0U, &root) == BEAM_OK,
              "spawn len_only/1 cyclic");
        p = vm.procs[beam_pid_slot(root)];
        off = p->heap_top;
        CHECK(p->heap_cap - off >= 2U, "space for cyclic cons");
        p->heap[off + 0U] = beam_make_int(1);
        p->heap[off + 1U] = beam_make_boxed(BEAM_TT_LIST, off);
        p->heap_top = off + 2U;
        p->x[0] = beam_make_boxed(BEAM_TT_LIST, off);
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w15_hof_extra", "len_only", 1),
              "erlang:length/1 rejects cyclic list with {badarg, Trace}");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 3. Tail-position (BEAM_CP_SENTINEL) cases */
    {
        beam_term_t arg = beam_make_int(0);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              beam_term_tag(res) == BEAM_TT_INT && beam_get_int(res) == 5,
              "tail_case(0) length returns 5");
        beam_vm_reset(&vm);

        arg = beam_make_int(1);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal),
              "tail_case(1) flatmap returns normal");
        int64_t expected_fm[6] = { 1, 10, 2, 20, 3, 30 };
        beam_term_t cur = res;
        for (int i = 0; i < 6; i++) {
            beam_term_t hd = 0, tl = 0;
            CHECK(beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, cur, &hd) == BEAM_OK &&
                  beam_term_tag(hd) == BEAM_TT_INT && beam_get_int(hd) == expected_fm[i] &&
                  beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, cur, &tl) == BEAM_OK,
                  "tail_flatmap element matches left-to-right");
            cur = tl;
        }
        CHECK(cur == BEAM_TERM_NIL, "tail_flatmap ends in nil");
        beam_vm_reset(&vm);

        arg = beam_make_int(2);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal),
              "tail_case(2) partition returns normal");
        uint32_t ar = 0U;
        beam_term_t sat = 0, nonsat = 0, hd = 0, tl = 0;
        CHECK(beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, res, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 0U, &sat) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 1U, &nonsat) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, sat, &hd) == BEAM_OK && beam_get_int(hd) == 2 &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, sat, &tl) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, tl, &hd) == BEAM_OK && beam_get_int(hd) == 4 &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, nonsat, &hd) == BEAM_OK && beam_get_int(hd) == 1 &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, nonsat, &tl) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, tl, &hd) == BEAM_OK && beam_get_int(hd) == 3,
              "tail_partition returns {[2,4],[1,3]}");
        beam_vm_reset(&vm);

        arg = beam_make_int(3);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == beam_make_atom(vm.a_ok),
              "tail_case(3) maps:foreach returns ok");
        beam_vm_reset(&vm);

        arg = beam_make_int(4);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal),
              "tail_case(4) maps:filtermap returns normal");
        uint32_t msz = 0U;
        CHECK(beam_buf_map_size(buf, BEAM_MSG_MAX_WORDS, res, &msz) == BEAM_OK && msz == 1U,
              "tail_maps_filtermap size == 1");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 4. Preemption under tight reduction budget */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "preempt_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w15 preempt_main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 100) &&
          vm.stats.yields > 0U,
          "w15 preempt_main yields and returns {ok, 100}");
    uint64_t preempt_yields = vm.stats.yields;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. GC + dynamic arena growth + exit shrink */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w15 grow_main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 136) &&
          vm.stats.gc_runs > 0U &&
          vm.stats.heap_growths > 0U,
          "w15 grow_main exercises GC and dynamic arena growth");
    uint64_t gc_runs = vm.stats.gc_runs;
    uint64_t peak_pages = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 6. Closure crashes preserve synthesized {lists|maps, HOF, 2} frame */
    const struct {
        const char *mod;
        const char *fun;
    } crash_cases[4] = {
        { "lists", "flatmap"   },
        { "lists", "partition" },
        { "maps",  "foreach"   },
        { "maps",  "filtermap" },
    };
    for (int i = 0; i < 4; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "crash_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w15 closure crash");
        uint32_t ar = 0U;
        beam_term_t r_trace = 0, f1 = 0, m = 0, fn = 0, fa = 0;
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f1) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 0U, &m) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 1U, &fn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 2U, &fa) == BEAM_OK &&
              atom_eq_cstr(&vm, m, crash_cases[i].mod) &&
              atom_eq_cstr(&vm, fn, crash_cases[i].fun) &&
              beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2,
              "w15 closure crash preserves synthesized HOF frame");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. {{case_clause, Got}, [{lists|maps, HOF, 2}, ...]} cases */
    const struct {
        const char *mod;
        const char *fun;
    } cc_cases[5] = {
        { "lists", "partition" },
        { "lists", "partition" },
        { "maps",  "filtermap" },
        { "maps",  "filtermap" },
        { "maps",  "filtermap" },
    };
    for (int i = 0; i < 5; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "cc_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w15 case_clause");
        uint32_t ar = 0U;
        beam_term_t r_tag = 0, d0 = 0, r_trace = 0, f0 = 0, m = 0, fn = 0, fa = 0;
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, r_tag, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 0U, &d0) == BEAM_OK &&
              atom_eq_cstr(&vm, d0, "case_clause") &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 0U, &m) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 1U, &fn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 2U, &fa) == BEAM_OK &&
              atom_eq_cstr(&vm, m, cc_cases[i].mod) &&
              atom_eq_cstr(&vm, fn, cc_cases[i].fun) &&
              beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2,
              "w15 case_clause trace matches expected HOF");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. {badarg, Trace} cases (0..2 length, 3..4 flatmap badret, 5..18 HOF badarg/nontail) */
    for (int i = 0; i < 19; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w15 badarg_case");
        if (i == 3 || i == 4) {
            uint32_t ar = 0U;
            beam_term_t r_tag = 0, r_trace = 0, f0 = 0, m = 0, fn = 0, fa = 0;
            CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
                  beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
                  atom_eq_cstr(&vm, r_tag, "badarg") &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
                  beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 0U, &m) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 1U, &fn) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 2U, &fa) == BEAM_OK &&
                  atom_eq_cstr(&vm, m, "lists") &&
                  atom_eq_cstr(&vm, fn, "flatmap") &&
                  beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2,
                  "w15 flatmap badret raises {badarg, [{lists, flatmap, 2}, ...]}");
        } else {
            CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
                  check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                         "w15_hof_extra", "badarg_case", 1),
                  "w15 badarg_case trace");
        }
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. {{badmap, M}, Trace} cases */
    for (int i = 0; i < 2; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "badmap_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w15 badmap_case");
        uint32_t ar = 0U;
        beam_term_t r_tag = 0, d0 = 0, r_trace = 0, f0 = 0, em = 0, efn = 0, efa = 0;
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, r_tag, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 0U, &d0) == BEAM_OK &&
              atom_eq_cstr(&vm, d0, "badmap") &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 0U, &em) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 1U, &efn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 2U, &efa) == BEAM_OK &&
              atom_eq_cstr(&vm, em, "w15_hof_extra") &&
              atom_eq_cstr(&vm, efn, "badmap_case") &&
              beam_term_tag(efa) == BEAM_TT_INT && beam_get_int(efa) == 1,
              "w15 badmap raises {{badmap, M}, Trace}");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 10. flatmap under tight 3-page cap -> {heap_limit, Trace} */
    beam_vm_init(&vm, aops, cops);
    beam_vm_set_max_proc_pages(&vm, 3U);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
    CHECK(beam_vm_spawn(&vm, mod_idx, "flatmap_heap_limit", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                 "lists", "flatmap", 2) &&
          vm.stats.heap_limit_kills == 1U,
          "w15 lists:flatmap/2 heap_limit enforced cleanly");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 11. Unknown arities fail closed with cap_denied */
    for (int i = 0; i < 6; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w15_hof_extra");
        CHECK(beam_vm_spawn(&vm, mod_idx, "unknown_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "unknown erlang/lists/maps arity denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w15_hof_extra (erlang:length/1 + lists:{flatmap,partition} + maps:{foreach,filtermap}, 0-alloc/cyclic, tail, GC=%llu, preempt yields=%llu, grow peak=%llup, badarg/badmap/case_clause/heap_limit, cap_denied)\n",
           (unsigned long long)gc_runs,
           (unsigned long long)preempt_yields,
           (unsigned long long)peak_pages);
    return 0;
}

/* Multi-asset mock store (concurrent open handles for hello.txt & config.txt). */
typedef struct multi_asset_slot {
    int open;
    int64_t handle;
    uint64_t size;
    const uint8_t *data;
} multi_asset_slot_t;

typedef struct multi_cap_ctx {
    int granted;
    int revoked;
    multi_asset_slot_t slots[2];
    int64_t next_handle;
} multi_cap_ctx_t;

static int mock_multi_pkg_open(void *ctx, uint64_t hi, uint64_t lo,
                               int64_t *out_handle, uint64_t *out_size) {
    multi_cap_ctx_t *c = (multi_cap_ctx_t *)ctx;
    if (!c->granted || c->revoked) {
        return -1;
    }
    const uint8_t *data = NULL;
    uint64_t size = 0U;
    if (hi == k_pal_hello_hi && lo == k_pal_hello_lo) {
        data = k_pal_hello_bytes;
        size = k_pal_hello_size;
    } else if (hi == k_pal_config_hi && lo == k_pal_config_lo) {
        data = k_pal_config_bytes;
        size = k_pal_config_size;
    } else {
        return -1;
    }
    for (int i = 0; i < 2; i++) {
        if (!c->slots[i].open) {
            c->slots[i].open = 1;
            c->slots[i].handle = c->next_handle++;
            c->slots[i].size = size;
            c->slots[i].data = data;
            *out_handle = c->slots[i].handle;
            *out_size = size;
            return 0;
        }
    }
    return -1;
}

static int mock_multi_pkg_read(void *ctx, int64_t handle, uint64_t offset,
                               void *dst, size_t len, int64_t *out_read) {
    multi_cap_ctx_t *c = (multi_cap_ctx_t *)ctx;
    if (c->revoked) {
        return -BEAM_CAP_ERR_REVOKED;
    }
    if (!c->granted) {
        return -BEAM_CAP_ERR_PERM;
    }
    for (int i = 0; i < 2; i++) {
        if (c->slots[i].open && c->slots[i].handle == handle) {
            if (offset >= c->slots[i].size) {
                *out_read = 0;
                return 0;
            }
            size_t avail = (size_t)(c->slots[i].size - offset);
            size_t n = (len < avail) ? len : avail;
            if (n > 0U) {
                memcpy(dst, c->slots[i].data + offset, n);
            }
            *out_read = (int64_t)n;
            return 0;
        }
    }
    return -BEAM_CAP_ERR_NOENT;
}

static int mock_multi_pkg_close(void *ctx, int64_t handle) {
    multi_cap_ctx_t *c = (multi_cap_ctx_t *)ctx;
    if (c->revoked) {
        return -BEAM_CAP_ERR_REVOKED;
    }
    if (!c->granted) {
        return -BEAM_CAP_ERR_PERM;
    }
    for (int i = 0; i < 2; i++) {
        if (c->slots[i].open && c->slots[i].handle == handle) {
            c->slots[i].open = 0;
            c->slots[i].handle = 0;
            return 0;
        }
    }
    return -BEAM_CAP_ERR_NOENT;
}

static int test_w16_lists_more(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = { 0 };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    host_cap_ctx_t cctx = { 0 };
    beam_cap_ops_t cops = { &cctx, mock_clock_ns, mock_get_random, mock_pkg_open,
                            mock_pkg_read, mock_pkg_close, mock_write_log,
                            NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0U;

    /* 1. main/0 -> {ok, 398} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w16_lists_more");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w16 main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 398),
          "w16 main returns {ok, 398}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. multi_asset/0 -> {ok, multi_ok} with concurrent hello.txt + config.txt */
    multi_cap_ctx_t mctx = { 0 };
    mctx.granted = 1;
    mctx.next_handle = 11;
    beam_cap_ops_t mcops = { &mctx, mock_clock_ns, mock_get_random, mock_multi_pkg_open,
                             mock_multi_pkg_read, mock_multi_pkg_close, mock_write_log,
                             NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL };
    beam_vm_init(&vm, aops, mcops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
    CHECK(beam_vm_spawn(&vm, mod_idx, "multi_asset", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w16 multi_asset");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "multi_ok") &&
          vm.stats.cap_pkg_bin_calls == 2U &&
          vm.stats.cap_pkg_read_calls == 5U &&
          vm.stats.cap_pkg_close_calls == 2U &&
          !mctx.slots[0].open && !mctx.slots[1].open,
          "w16 multi_asset verifies concurrent hello.txt + config.txt handles");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 3. tail_case(1..4) with BEAM_CP_SENTINEL return */
    for (int i = 1; i <= 4; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal),
              "w16 tail_case succeeds");
        if (i == 1) {
            beam_term_t h = 0, e0 = 0, e1 = 0;
            CHECK(beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &h) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, h, 0U, &e0) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, h, 1U, &e1) == BEAM_OK &&
                  e0 == beam_make_int(1) && e1 == beam_make_int(40),
                  "w16 tail zip result");
        } else if (i == 2) {
            beam_term_t l0 = 0, l1 = 0, h0 = 0, h1 = 0;
            CHECK(beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 0U, &l0) == BEAM_OK &&
                  beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, res, 1U, &l1) == BEAM_OK &&
                  beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, l0, &h0) == BEAM_OK &&
                  beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, l1, &h1) == BEAM_OK &&
                  h0 == beam_make_int(1) && h1 == beam_make_int(10),
                  "w16 tail unzip result");
        } else if (i == 3) {
            beam_term_t h = 0;
            CHECK(beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &h) == BEAM_OK &&
                  h == beam_make_int(1),
                  "w16 tail takewhile result");
        } else {
            beam_term_t h = 0;
            CHECK(beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &h) == BEAM_OK &&
                  h == beam_make_int(4),
                  "w16 tail dropwhile result");
        }
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 4. preempt_main/0 -> {ok, 325}, yields > 0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
    CHECK(beam_vm_spawn(&vm, mod_idx, "preempt_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 325) &&
          vm.stats.yields > 0U,
          "w16 preempt_main yields and returns {ok, 325}");
    uint64_t preempt_yields = vm.stats.yields;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. grow_main/0 -> {ok, 3240}, forces GC + dynamic arena growth + exit shrink */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 3240) &&
          vm.stats.heap_growths >= 1U &&
          vm.stats.heap_shrinks == 1U &&
          vm.stats.heap_peak_pages >= 4U,
          "w16 grow_main exercises GC + 3p->4p growth + exit shrink");
    uint64_t peak_pages = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 6. gc_takewhile_env/0 -> {ok, 210}, Cheney GC survival mid-takewhile */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
    CHECK(beam_vm_spawn(&vm, mod_idx, "gc_takewhile_env", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 210) &&
          vm.stats.gc_runs >= 1U,
          "w16 gc_takewhile_env survives Cheney GC");
    uint64_t gc_runs = vm.stats.gc_runs;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 7. Closure crashes preserve synthesized {lists, takewhile|dropwhile, 2} frame */
    const char *crash_funs[2] = { "takewhile", "dropwhile" };
    for (int i = 0; i < 2; i++) {
        beam_term_t arg = beam_make_int(i + 1);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
        CHECK(beam_vm_spawn(&vm, mod_idx, "crash_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w16 crash_case");
        uint32_t ar = 0U;
        beam_term_t r_trace = 0, f1 = 0, m = 0, fn = 0, fa = 0;
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, r_trace, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f1) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 0U, &m) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 1U, &fn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f1, 2U, &fa) == BEAM_OK &&
              atom_eq_cstr(&vm, m, "lists") &&
              atom_eq_cstr(&vm, fn, crash_funs[i]) &&
              beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2,
              "w16 closure crash preserves synthesized HOF frame");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. {{case_clause, Got}, [{lists, takewhile|dropwhile, 2}, ...]} */
    const char *cc_funs[4] = { "takewhile", "takewhile", "dropwhile", "dropwhile" };
    for (int i = 0; i < 4; i++) {
        beam_term_t arg = beam_make_int(i + 1);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
        CHECK(beam_vm_spawn(&vm, mod_idx, "cc_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              "run w16 cc_case");
        uint32_t ar = 0U;
        beam_term_t r_tag = 0, d0 = 0, r_trace = 0, f0 = 0, m = 0, fn = 0, fa = 0;
        CHECK(beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &r_tag) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, r_tag, &ar) == BEAM_OK && ar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, r_tag, 0U, &d0) == BEAM_OK &&
              atom_eq_cstr(&vm, d0, "case_clause") &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &r_trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, r_trace, &f0) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 0U, &m) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 1U, &fn) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, f0, 2U, &fa) == BEAM_OK &&
              atom_eq_cstr(&vm, m, "lists") &&
              atom_eq_cstr(&vm, fn, cc_funs[i]) &&
              beam_term_tag(fa) == BEAM_TT_INT && beam_get_int(fa) == 2,
              "w16 case_clause trace matches expected HOF");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. 26 {badarg, Trace} cases */
    for (int i = 1; i <= 26; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
        CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w16_lists_more", "badarg_case", 1),
              "w16 badarg_case trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 10. 5 forged cyclic list cases (zip left/right, unzip, takewhile, dropwhile) */
    for (int i = 1; i <= 5; i++) {
        beam_term_t args[2] = { BEAM_TERM_NIL, beam_make_int(i) };
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
        CHECK(beam_vm_spawn(&vm, mod_idx, "cycle_case", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn w16 cycle_case");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        CHECK(p != NULL && p->heap_cap >= 2U, "valid proc heap for cycle injection");
        beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[0] = beam_make_int(1);
        p->heap[1] = cyc;
        p->heap_top = 2U;
        p->x[0] = cyc;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w16_lists_more", "cycle_case", 2),
              "w16 forged cycle rejected with badarg trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 11. heap_limit under tight 3-page cap (zip & unzip) */
    for (int i = 1; i <= 2; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "set tight 3p cap");
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
        CHECK(beam_vm_spawn(&vm, mod_idx, "heap_limit_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                     "w16_lists_more", "heap_limit_case", 1) &&
              vm.stats.heap_limit_kills == 1U,
              "w16 heap_limit_case enforces 3p cap");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 12. 5 unknown arities fail closed with cap_denied */
    for (int i = 1; i <= 5; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w16_lists_more");
        CHECK(beam_vm_spawn(&vm, mod_idx, "unknown_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "w16 unknown lists arity denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w16_lists_more (lists:{zip/2,unzip/1,takewhile/2,dropwhile/2} + multi-asset config.txt, tail, GC=%llu, preempt yields=%llu, grow peak=%llup, 26 badarg, 5 cyclic, 4 case_clause, 2 heap_limit, 5 cap_denied)\n",
           (unsigned long long)gc_runs,
           (unsigned long long)preempt_yields,
           (unsigned long long)peak_pages);
    return 0;
}

static int test_w17_lists_util(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    uint32_t mod_idx = 0U;
    beam_term_t root = 0, reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];

    /* 1. main/0 -> {ok, 1717} (seq/2, seq/3, split/2, last/1, nth/2, nthtail/2, 61-bit extremes, bif1/2/gc_bif3, tail calls) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w17_lists_util");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn w17_lists_util:main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1717),
          "w17_lists_util:main returns {ok, 1717}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Zero-alloc verification for last/1, nth/2, nthtail/2, and empty seq/2,3 */
    {
        /* tail_last([10, 20, 30]) -> 30, 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        beam_term_t dummy = BEAM_TERM_NIL;
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_last", 1U, &dummy, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_last");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        p->heap[0] = beam_make_int(30); p->heap[1] = BEAM_TERM_NIL;
        p->heap[2] = beam_make_int(20); p->heap[3] = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[4] = beam_make_int(10); p->heap[5] = beam_make_boxed(BEAM_TT_LIST, 2U);
        p->heap_top = 6U;
        p->x[0] = beam_make_boxed(BEAM_TT_LIST, 4U);
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              beam_term_tag(res) == BEAM_TT_INT && beam_get_int(res) == 30 &&
              p->heap_top == before,
              "lists:last/1 is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* tail_nth(2, [10, 20, 30]) -> 20, 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        beam_term_t nth_args[2] = { beam_make_int(2), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_nth", 2U, nth_args, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_nth");
        p = vm.procs[beam_pid_slot(root)];
        p->heap[0] = beam_make_int(30); p->heap[1] = BEAM_TERM_NIL;
        p->heap[2] = beam_make_int(20); p->heap[3] = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[4] = beam_make_int(10); p->heap[5] = beam_make_boxed(BEAM_TT_LIST, 2U);
        p->heap_top = 6U;
        p->x[1] = beam_make_boxed(BEAM_TT_LIST, 4U);
        before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              beam_term_tag(res) == BEAM_TT_INT && beam_get_int(res) == 20 &&
              p->heap_top == before,
              "lists:nth/2 is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* tail_nthtail(2, [10, 20, 30]) -> [30], 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        beam_term_t nt_args[2] = { beam_make_int(2), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_nthtail", 2U, nt_args, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_nthtail");
        p = vm.procs[beam_pid_slot(root)];
        p->heap[0] = beam_make_int(30); p->heap[1] = BEAM_TERM_NIL;
        p->heap[2] = beam_make_int(20); p->heap[3] = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[4] = beam_make_int(10); p->heap[5] = beam_make_boxed(BEAM_TT_LIST, 2U);
        p->heap_top = 6U;
        p->x[1] = beam_make_boxed(BEAM_TT_LIST, 4U);
        before = p->heap_top;
        beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &hd) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, res, &tl) == BEAM_OK &&
              beam_get_int(hd) == 30 && tl == BEAM_TERM_NIL &&
              p->heap_top == before,
              "lists:nthtail/2 is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* tail_seq(5, 4) -> [], 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        beam_term_t s2_args[2] = { beam_make_int(5), beam_make_int(4) };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_seq", 2U, s2_args, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_seq empty");
        p = vm.procs[beam_pid_slot(root)];
        before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == BEAM_TERM_NIL && p->heap_top == before,
              "lists:seq/2 empty range is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* tail_seq3(1, -1, 2) -> [], 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        beam_term_t s3_args[3] = { beam_make_int(1), beam_make_int(-1), beam_make_int(2) };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_seq3", 3U, s3_args, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_seq3 empty");
        p = vm.procs[beam_pid_slot(root)];
        before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == BEAM_TERM_NIL && p->heap_top == before,
              "lists:seq/3 empty range is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 3. grow_main/0 -> {ok, 861}, forces GC + dynamic arena growth + exit shrink */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 861) &&
          vm.stats.heap_growths >= 1U &&
          vm.stats.heap_shrinks == 1U &&
          vm.stats.heap_peak_pages >= 4U,
          "w17 grow_main exercises GC + 3p->4p growth + exit shrink");
    uint64_t peak_pages = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. 23 badarg traces (split/2, seq/2, seq/3, 61-bit boundary, non-tail bif2/gc_bif3) */
    for (int i = 1; i <= 23; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w17_lists_util", "badarg_case", 1),
              "w17 badarg_case trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 5. 21 function_clause traces (last/1, nth/2, nthtail/2, non-tail bif1/bif2) */
    for (int i = 1; i <= 21; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        CHECK(beam_vm_spawn(&vm, mod_idx, "fc_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "function_clause",
                                     "w17_lists_util", "fc_case", 1),
              "w17 fc_case trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 6. 5 forged cyclic list cases (split x2 -> badarg; last/nth/nthtail -> function_clause) */
    for (int i = 1; i <= 5; i++) {
        beam_term_t args[2] = { BEAM_TERM_NIL, beam_make_int(i) };
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        CHECK(beam_vm_spawn(&vm, mod_idx, "cycle_case", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn w17 cycle_case");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        CHECK(p != NULL && p->heap_cap >= 2U, "valid proc heap for cycle injection");
        beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[0] = beam_make_int(1);
        p->heap[1] = cyc;
        p->heap_top = 2U;
        p->x[0] = cyc;
        const char *expected = (i <= 2) ? "badarg" : "function_clause";
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, expected,
                                     "w17_lists_util", "cycle_case", 2),
              "w17 forged cycle rejected with exact reason");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. 5 heap_limit cases under tight 3-page cap (seq/2, seq/3 61-bit overflow, split/2) */
    for (int i = 1; i <= 5; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "set tight 3p cap");
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        CHECK(beam_vm_spawn(&vm, mod_idx, "heap_limit_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                     "w17_lists_util", "heap_limit_case", 1) &&
              vm.stats.heap_limit_kills == 1U,
              "w17 heap_limit_case enforces 3p cap / overflow bound");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. 7 unknown arities fail closed with cap_denied */
    for (int i = 1; i <= 7; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w17_lists_util");
        CHECK(beam_vm_spawn(&vm, mod_idx, "unknown_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "w17 unknown lists arity denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w17_lists_util (lists:{split/2,seq/2,seq/3,last/1,nthtail/2,nth/2}, 0-alloc, 61-bit extremes, grow peak=%llup, 23 badarg, 21 fc, 5 cyclic, 5 heap_limit, 7 cap_denied)\n",
           (unsigned long long)peak_pages);
    return 0;
}

static int test_w18_lists_maps(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    beam_term_t root = 0, reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0U;

    /* 1. main/0 -> {ok, 1818} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w18_lists_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1818),
          "w18_lists_maps:main returns {ok, 1818}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Zero-alloc fast paths: sum/1, duplicate(0,_), sublist/2 (0), sublist/3 (past end), droplast([x]) */
    {
        /* tail_sum([10, 20, 30]) -> 60, 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        beam_term_t src_heap[6] = {
            beam_make_int(10), beam_make_boxed(BEAM_TT_LIST, 2U),
            beam_make_int(20), beam_make_boxed(BEAM_TT_LIST, 4U),
            beam_make_int(30), BEAM_TERM_NIL
        };
        beam_term_t arg = beam_make_boxed(BEAM_TT_LIST, 0U);
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_sum", 1U, &arg, src_heap, 6U, &root) == BEAM_OK,
              "spawn tail_sum");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == beam_make_int(60) && p->heap_top == before,
              "lists:sum/1 is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* tail_dup(0, 99) -> [], 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        beam_term_t dargs[2] = { beam_make_int(0), beam_make_int(99) };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_dup", 2U, dargs, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_dup 0");
        p = vm.procs[beam_pid_slot(root)];
        before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == BEAM_TERM_NIL && p->heap_top == before,
              "lists:duplicate(0, _) is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* tail_sub2([10, 20, 30], 0) -> [], 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        beam_term_t s2args[2] = { beam_make_boxed(BEAM_TT_LIST, 0U), beam_make_int(0) };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_sub2", 2U, s2args, src_heap, 6U, &root) == BEAM_OK,
              "spawn tail_sub2 0");
        p = vm.procs[beam_pid_slot(root)];
        before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == BEAM_TERM_NIL && p->heap_top == before,
              "lists:sublist(L, 0) is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* tail_sub3([10, 20, 30], 5, 2) -> [], 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        beam_term_t s3args[3] = { beam_make_boxed(BEAM_TT_LIST, 0U), beam_make_int(5), beam_make_int(2) };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_sub3", 3U, s3args, src_heap, 6U, &root) == BEAM_OK,
              "spawn tail_sub3 past end");
        p = vm.procs[beam_pid_slot(root)];
        before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == BEAM_TERM_NIL && p->heap_top == before,
              "lists:sublist(L, past_end, _) is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

        /* tail_drop([10]) -> [], 0 words allocated */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        beam_term_t single_heap[2] = { beam_make_int(10), BEAM_TERM_NIL };
        beam_term_t d1arg = beam_make_boxed(BEAM_TT_LIST, 0U);
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_drop", 1U, &d1arg, single_heap, 2U, &root) == BEAM_OK,
              "spawn tail_drop single");
        p = vm.procs[beam_pid_slot(root)];
        before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == BEAM_TERM_NIL && p->heap_top == before,
              "lists:droplast([X]) is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 3. grow_main/0 -> {ok, 1899}, forces GC + dynamic arena growth + exit shrink */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1899) &&
          vm.stats.heap_growths >= 1U &&
          vm.stats.heap_shrinks == 1U &&
          vm.stats.heap_peak_pages >= 4U,
          "w18 grow_main exercises GC + 3p->4p+ growth + exit shrink");
    uint64_t peak_pages = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 4. 15 badarg traces (lists:sum/1, maps:from_keys/2 including badarg > system_limit precedence) */
    for (int i = 1; i <= 15; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w18_lists_maps", "badarg_case", 1),
              "w18 badarg_case trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 5. 2 system_limit traces (maps:from_keys/2 > 32 unique keys) */
    for (int i = 1; i <= 2; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        CHECK(beam_vm_spawn(&vm, mod_idx, "system_limit_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "system_limit",
                                     "w18_lists_maps", "system_limit_case", 1),
              "w18 system_limit_case trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 6. 28 function_clause traces (duplicate/2, sublist/2, sublist/3, droplast/1) */
    for (int i = 1; i <= 28; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        CHECK(beam_vm_spawn(&vm, mod_idx, "fc_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "function_clause",
                                     "w18_lists_maps", "fc_case", 1),
              "w18 fc_case trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. 6 forged cyclic list cases (sum/from_keys -> badarg; sublist x3/droplast -> function_clause) */
    for (int i = 1; i <= 6; i++) {
        beam_term_t args[2] = { BEAM_TERM_NIL, beam_make_int(i) };
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        CHECK(beam_vm_spawn(&vm, mod_idx, "cycle_case", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn w18 cycle_case");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        CHECK(p != NULL && p->heap_cap >= 2U, "valid proc heap for cycle injection");
        beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[0] = beam_make_int(1);
        p->heap[1] = cyc;
        p->heap_top = 2U;
        p->x[0] = cyc;
        const char *expected = (i <= 2) ? "badarg" : "function_clause";
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, expected,
                                     "w18_lists_maps", "cycle_case", 2),
              "w18 forged cycle rejected with exact reason");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. 5 heap_limit cases under tight 3-page cap (duplicate x2 incl. overflow, sublist x2, droplast) */
    for (int i = 1; i <= 5; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "set tight 3p cap");
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        CHECK(beam_vm_spawn(&vm, mod_idx, "heap_limit_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                     "w18_lists_maps", "heap_limit_case", 1) &&
              vm.stats.heap_limit_kills == 1U,
              "w18 heap_limit_case enforces 3p cap / overflow bound");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. 10 unknown arities fail closed with cap_denied */
    for (int i = 1; i <= 10; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w18_lists_maps");
        CHECK(beam_vm_spawn(&vm, mod_idx, "unknown_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "w18 unknown lists/maps arity denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w18_lists_maps (lists:{sum/1,duplicate/2,sublist/2,sublist/3,droplast/1} + maps:from_keys/2, 0-alloc, 61-bit wrap, grow peak=%llup, 15 badarg, 2 system_limit, 28 fc, 6 cyclic, 5 heap_limit, 10 cap_denied)\n",
           (unsigned long long)peak_pages);
    return 0;
}

static int test_term_cmp_direct(void) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    beam_vm_init(&vm, aops, cops);

    uint32_t a_empty = 0U, a_a = 0U, a_ab = 0U, a_b = 0U, a_hi = 0U, a_c = 0U;
    CHECK(beam_vm_intern_atom(&vm, "", 0U, &a_empty) == BEAM_OK, "intern ''");
    CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_a) == BEAM_OK, "intern a");
    CHECK(beam_vm_intern_atom(&vm, "ab", 2U, &a_ab) == BEAM_OK, "intern ab");
    CHECK(beam_vm_intern_atom(&vm, "b", 1U, &a_b) == BEAM_OK, "intern b");
    CHECK(beam_vm_intern_atom(&vm, "c", 1U, &a_c) == BEAM_OK, "intern c");
    CHECK(beam_vm_intern_atom(&vm, "\x80", 1U, &a_hi) == BEAM_OK, "intern 0x80");

    beam_term_t ha[1024];
    beam_term_t hb[1024];
    uint32_t ta = 0U, tb = 0U;
    int c = 0;

    /* Helper macros for building boxed terms in ha/hb */
    uint32_t fun_a_off = ta;
    ha[ta++] = BEAM_HDR_FUN_MAGIC | 1ULL;
    ha[ta++] = ((uint64_t)1U << 32) | 0U;
    ha[ta++] = ((uint64_t)1U << 32) | 10U;
    ha[ta++] = beam_make_int(5);
    beam_term_t fun_a = beam_make_boxed(BEAM_TT_TUPLE, fun_a_off);

    uint32_t fun_b_off = ta;
    ha[ta++] = BEAM_HDR_FUN_MAGIC | 1ULL;
    ha[ta++] = ((uint64_t)1U << 32) | 0U;
    ha[ta++] = ((uint64_t)1U << 32) | 10U;
    ha[ta++] = beam_make_int(9);
    beam_term_t fun_b = beam_make_boxed(BEAM_TT_TUPLE, fun_b_off);

    uint32_t fun_ar2_off = ta;
    ha[ta++] = BEAM_HDR_FUN_MAGIC | 0ULL;
    ha[ta++] = ((uint64_t)1U << 32) | 0U;
    ha[ta++] = ((uint64_t)2U << 32) | 1U;
    beam_term_t fun_ar2 = beam_make_boxed(BEAM_TT_TUPLE, fun_ar2_off);

    uint32_t tup0_off = ta;
    ha[ta++] = 0ULL;
    beam_term_t tup0 = beam_make_boxed(BEAM_TT_TUPLE, tup0_off);

    uint32_t tup1_off = ta;
    ha[ta++] = 1ULL;
    ha[ta++] = beam_make_int(99);
    beam_term_t tup1 = beam_make_boxed(BEAM_TT_TUPLE, tup1_off);

    uint32_t tup2a_off = ta;
    ha[ta++] = 2ULL;
    ha[ta++] = beam_make_int(1);
    ha[ta++] = beam_make_int(2);
    beam_term_t tup2a = beam_make_boxed(BEAM_TT_TUPLE, tup2a_off);

    uint32_t tup2b_off = ta;
    ha[ta++] = 2ULL;
    ha[ta++] = beam_make_int(1);
    ha[ta++] = beam_make_int(3);
    beam_term_t tup2b = beam_make_boxed(BEAM_TT_TUPLE, tup2b_off);

    uint32_t map0_off = ta;
    ha[ta++] = BEAM_HDR_MAP_MAGIC | 0ULL;
    beam_term_t map0 = beam_make_boxed(BEAM_TT_TUPLE, map0_off);

    /* #{a => 2, b => 1} vs #{a => 1, c => 0} (OTP: keys compared before values!) */
    uint32_t map_ab_off = ta;
    ha[ta++] = BEAM_HDR_MAP_MAGIC | 2ULL;
    ha[ta++] = beam_make_atom(a_b); ha[ta++] = beam_make_int(1);
    ha[ta++] = beam_make_atom(a_a); ha[ta++] = beam_make_int(2);
    beam_term_t map_ab = beam_make_boxed(BEAM_TT_TUPLE, map_ab_off);

    uint32_t map_ac_off = ta;
    ha[ta++] = BEAM_HDR_MAP_MAGIC | 2ULL;
    ha[ta++] = beam_make_atom(a_a); ha[ta++] = beam_make_int(1);
    ha[ta++] = beam_make_atom(a_c); ha[ta++] = beam_make_int(0);
    beam_term_t map_ac = beam_make_boxed(BEAM_TT_TUPLE, map_ac_off);

    /* Cross-heap copy of map_ab with reversed insertion order in hb */
    uint32_t map_ab_b_off = tb;
    hb[tb++] = BEAM_HDR_MAP_MAGIC | 2ULL;
    hb[tb++] = beam_make_atom(a_a); hb[tb++] = beam_make_int(2);
    hb[tb++] = beam_make_atom(a_b); hb[tb++] = beam_make_int(1);
    beam_term_t map_ab_b = beam_make_boxed(BEAM_TT_TUPLE, map_ab_b_off);

    /* Deeply nested map key in BOTH ha and hb */
    uint32_t nkey_a_off = ta;
    ha[ta++] = BEAM_HDR_MAP_MAGIC | 2ULL;
    ha[ta++] = beam_make_atom(a_b); ha[ta++] = beam_make_int(20);
    ha[ta++] = beam_make_atom(a_a); ha[ta++] = beam_make_int(10);
    beam_term_t nkey_a = beam_make_boxed(BEAM_TT_TUPLE, nkey_a_off);

    uint32_t nkey_b_off = tb;
    hb[tb++] = BEAM_HDR_MAP_MAGIC | 2ULL;
    hb[tb++] = beam_make_atom(a_a); hb[tb++] = beam_make_int(10);
    hb[tb++] = beam_make_atom(a_b); hb[tb++] = beam_make_int(20);
    beam_term_t nkey_b = beam_make_boxed(BEAM_TT_TUPLE, nkey_b_off);

    uint32_t outer_a_off = ta;
    ha[ta++] = BEAM_HDR_MAP_MAGIC | 2ULL;
    ha[ta++] = nkey_a; ha[ta++] = beam_make_int(1);
    ha[ta++] = beam_make_atom(a_a); ha[ta++] = beam_make_int(2);
    beam_term_t outer_a = beam_make_boxed(BEAM_TT_TUPLE, outer_a_off);

    uint32_t outer_b_off = tb;
    hb[tb++] = BEAM_HDR_MAP_MAGIC | 2ULL;
    hb[tb++] = beam_make_atom(a_a); hb[tb++] = beam_make_int(2);
    hb[tb++] = nkey_b; hb[tb++] = beam_make_int(1);
    beam_term_t outer_b = beam_make_boxed(BEAM_TT_TUPLE, outer_b_off);

    uint32_t list1_off = ta;
    ha[ta++] = beam_make_int(1);
    ha[ta++] = BEAM_TERM_NIL;
    beam_term_t list1 = beam_make_boxed(BEAM_TT_LIST, list1_off);

    uint32_t bin0_off = ta;
    ha[ta++] = 0ULL;
    beam_term_t bin0 = beam_make_boxed(BEAM_TT_BIN, bin0_off);

    uint32_t bin_ff_off = ta;
    ha[ta++] = 1ULL;
    ha[ta++] = 0xFFULL;
    beam_term_t bin_ff = beam_make_boxed(BEAM_TT_BIN, bin_ff_off);

    /* Full 10-rank OTP matrix: reflexivity, strict ordering, antisymmetry, transitivity */
    beam_term_t ordered[] = {
        beam_make_int(-(1LL << 60)),
        beam_make_int(-1),
        beam_make_int(0),
        beam_make_int((1LL << 60) - 1),
        beam_make_atom(a_empty),
        beam_make_atom(a_a),
        beam_make_atom(a_ab),
        beam_make_atom(a_b),
        beam_make_atom(a_hi),
        beam_make_ref(1ULL),
        beam_make_ref(2ULL),
        fun_a,
        fun_b,
        fun_ar2,
        beam_make_pid(1U, 1U),
        beam_make_pid(2U, 1U),
        beam_make_pid(0U, 2U),
        tup0,
        tup1,
        tup2a,
        tup2b,
        map0,
        map_ab,
        map_ac,
        BEAM_TERM_NIL,
        list1,
        bin0,
        bin_ff
    };
    size_t n_ord = sizeof(ordered) / sizeof(ordered[0]);
    for (size_t i = 0U; i < n_ord; i++) {
        CHECK(beam_term_cmp(&vm, ha, ta, ordered[i], ha, ta, ordered[i], &c) == BEAM_OK && c == 0,
              "term_cmp reflexivity");
        for (size_t j = i + 1U; j < n_ord; j++) {
            int c1 = 0, c2 = 0;
            CHECK(beam_term_cmp(&vm, ha, ta, ordered[i], ha, ta, ordered[j], &c1) == BEAM_OK && c1 == -1,
                  "term_cmp strict OTP ascending order");
            CHECK(beam_term_cmp(&vm, ha, ta, ordered[j], ha, ta, ordered[i], &c2) == BEAM_OK && c2 == 1,
                  "term_cmp antisymmetry");
        }
    }

    /* Cross-heap map equality & nested-key map equality */
    CHECK(beam_term_cmp(&vm, ha, ta, map_ab, hb, tb, map_ab_b, &c) == BEAM_OK && c == 0,
          "cross-heap map insertion-order equality");
    CHECK(beam_term_cmp(&vm, ha, ta, outer_a, hb, tb, outer_b, &c) == BEAM_OK && c == 0,
          "cross-heap nested map-key equality");
    CHECK(beam_term_cmp(&vm, ha, ta, map_ab, ha, ta, map_ac, &c) == BEAM_OK && c == -1,
          "OTP map ordering compares sorted keys before values");

    /* Long proper list (120 elements) — tail chasing must NOT hit depth limit 16 */
    {
        beam_term_t cur_a = BEAM_TERM_NIL;
        beam_term_t cur_b = BEAM_TERM_NIL;
        for (int i = 119; i >= 0; i--) {
            uint32_t oa = ta;
            ha[ta++] = beam_make_int(i);
            ha[ta++] = cur_a;
            cur_a = beam_make_boxed(BEAM_TT_LIST, oa);
            uint32_t ob = tb;
            hb[tb++] = beam_make_int(i == 119 ? i + 1 : i);
            hb[tb++] = cur_b;
            cur_b = beam_make_boxed(BEAM_TT_LIST, ob);
        }
        CHECK(beam_term_cmp(&vm, ha, ta, cur_a, hb, tb, cur_b, &c) == BEAM_OK && c == -1,
              "120-element list comparison succeeds without hitting depth bound");
    }

    /* Wide tuple (60 elements) — uses O(1) work stack slot */
    {
        uint32_t wa = ta;
        ha[ta++] = 60ULL;
        for (int i = 0; i < 60; i++) ha[ta++] = beam_make_int(i);
        uint32_t wb = tb;
        hb[tb++] = 60ULL;
        for (int i = 0; i < 60; i++) hb[tb++] = beam_make_int(i == 59 ? 99 : i);
        CHECK(beam_term_cmp(&vm, ha, ta, beam_make_boxed(BEAM_TT_TUPLE, wa),
                            hb, tb, beam_make_boxed(BEAM_TT_TUPLE, wb), &c) == BEAM_OK && c == -1,
              "60-element wide tuple comparison succeeds");
    }

    /* Forged cycles and DAG blowup must fail closed with BEAM_ERR_OVERFLOW */
    {
        beam_term_t cyc_l = beam_make_boxed(BEAM_TT_LIST, ta);
        ha[ta++] = beam_make_int(1);
        ha[ta++] = cyc_l;
        CHECK(beam_term_cmp(&vm, ha, ta, cyc_l, ha, ta, cyc_l, &c) == BEAM_ERR_OVERFLOW,
              "forged cyclic list fails closed");

        beam_term_t cyc_nl = beam_make_boxed(BEAM_TT_LIST, ta);
        ha[ta++] = cyc_nl;
        ha[ta++] = BEAM_TERM_NIL;
        CHECK(beam_term_cmp(&vm, ha, ta, cyc_nl, ha, ta, cyc_nl, &c) == BEAM_ERR_OVERFLOW,
              "forged nested cyclic list fails closed");

        beam_term_t cyc_t = beam_make_boxed(BEAM_TT_TUPLE, ta);
        ha[ta++] = 1ULL;
        ha[ta++] = cyc_t;
        CHECK(beam_term_cmp(&vm, ha, ta, cyc_t, ha, ta, cyc_t, &c) == BEAM_ERR_OVERFLOW,
              "forged cyclic tuple fails closed");

        beam_term_t cyc_mk = beam_make_boxed(BEAM_TT_TUPLE, ta);
        ha[ta++] = BEAM_HDR_MAP_MAGIC | 1ULL;
        ha[ta++] = cyc_mk;
        ha[ta++] = beam_make_int(1);
        CHECK(beam_term_cmp(&vm, ha, ta, cyc_mk, ha, ta, cyc_mk, &c) == BEAM_ERR_OVERFLOW,
              "forged cyclic map key fails closed");

        beam_term_t dag = beam_make_boxed(BEAM_TT_TUPLE, ta);
        ha[ta++] = 2ULL; ha[ta++] = beam_make_int(1); ha[ta++] = beam_make_int(1);
        for (int i = 0; i < 18; i++) {
            beam_term_t next = beam_make_boxed(BEAM_TT_TUPLE, ta);
            ha[ta++] = 2ULL; ha[ta++] = dag; ha[ta++] = dag;
            dag = next;
        }
        CHECK(beam_term_cmp(&vm, ha, ta, dag, ha, ta, dag, &c) == BEAM_ERR_OVERFLOW,
              "deep DAG blowup fails closed");
    }

    /* Corrupt offsets, headers, atom IDs fail closed */
    {
        CHECK(beam_term_cmp(&vm, ha, ta, beam_make_int(1), ha, ta,
                            beam_make_boxed(BEAM_TT_TUPLE, ta + 5U), &c) == BEAM_ERR_OVERFLOW,
              "oob tuple offset fails closed");
        CHECK(beam_term_cmp(&vm, ha, ta, beam_make_atom(999U), ha, ta,
                            beam_make_atom(a_a), &c) == BEAM_ERR_BAD_ARG,
              "invalid atom id fails closed");
        uint32_t bad_bin = ta;
        ha[ta++] = UINT64_MAX;
        CHECK(beam_term_cmp(&vm, ha, ta, beam_make_boxed(BEAM_TT_BIN, bad_bin),
                            ha, ta, beam_make_boxed(BEAM_TT_BIN, bad_bin), &c) == BEAM_ERR_OVERFLOW,
              "corrupt UINT64_MAX bin length fails closed");
        uint32_t bad_tup = ta;
        ha[ta++] = UINT64_MAX;
        CHECK(beam_term_cmp(&vm, ha, ta, beam_make_boxed(BEAM_TT_TUPLE, bad_tup),
                            ha, ta, beam_make_boxed(BEAM_TT_TUPLE, bad_tup), &c) == BEAM_ERR_OVERFLOW,
              "corrupt UINT64_MAX tuple arity fails closed");
        uint32_t bad_map = ta;
        ha[ta++] = BEAM_HDR_MAP_MAGIC | (BEAM_MAP_MAX_PAIRS + 1ULL);
        CHECK(beam_term_cmp(&vm, ha, ta, beam_make_boxed(BEAM_TT_TUPLE, bad_map),
                            ha, ta, beam_make_boxed(BEAM_TT_TUPLE, bad_map), &c) == BEAM_ERR_OVERFLOW,
              "corrupt map pair count fails closed");
        uint32_t bad_ms = ta;
        ha[ta++] = BEAM_HDR_MS_MAGIC;
        CHECK(beam_term_cmp(&vm, ha, ta, beam_make_boxed(BEAM_TT_TUPLE, bad_ms),
                            ha, ta, beam_make_int(1), &c) == BEAM_ERR_BAD_ARG,
              "match-state header fails closed");
        uint32_t bad_fun = ta;
        ha[ta++] = BEAM_HDR_FUN_MAGIC | (BEAM_FUN_MAX_FREE + 1ULL);
        ha[ta++] = 0ULL; ha[ta++] = 0ULL;
        CHECK(beam_term_cmp(&vm, ha, ta, beam_make_boxed(BEAM_TT_TUPLE, bad_fun),
                            ha, ta, beam_make_boxed(BEAM_TT_TUPLE, bad_fun), &c) == BEAM_ERR_OVERFLOW,
              "corrupt fun nfree fails closed");
    }

    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    printf("PASS: test_term_cmp_direct (10-rank OTP matrix, antisymmetry, cross-heap maps, 120-elem list, 60-elem tuple, cycles/DAG, corrupt headers)\n");
    return 0;
}

static int test_w19_sort(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    beam_term_t root = 0, reason = 0, res = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0U;

    /* 1. main/0 -> {ok, 1919} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w19_sort");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1919),
          "w19_sort:main returns {ok, 1919}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Zero-alloc checks for [] and [X] in both sort/1 and usort/1 */
    {
        const char *funs[2] = { "tail_sort", "tail_usort" };
        beam_term_t single_heap[2] = { beam_make_int(77), BEAM_TERM_NIL };
        for (int f = 0; f < 2; f++) {
            /* [] */
            beam_vm_init(&vm, aops, cops);
            CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w19_sort");
            beam_term_t arg = BEAM_TERM_NIL;
            CHECK(beam_vm_spawn(&vm, mod_idx, funs[f], 1U, &arg, NULL, 0U, &root) == BEAM_OK,
                  "spawn zero-alloc nil");
            beam_proc_t *p = vm.procs[beam_pid_slot(root)];
            uint32_t before = p->heap_top;
            CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
                  reason == beam_make_atom(vm.a_normal) &&
                  res == BEAM_TERM_NIL && p->heap_top == before,
                  "sort/usort([]) is zero-alloc");
            beam_vm_reset(&vm);
            CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

            /* [77] */
            beam_vm_init(&vm, aops, cops);
            CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w19_sort");
            arg = beam_make_boxed(BEAM_TT_LIST, 0U);
            CHECK(beam_vm_spawn(&vm, mod_idx, funs[f], 1U, &arg, single_heap, 2U, &root) == BEAM_OK,
                  "spawn zero-alloc singleton");
            p = vm.procs[beam_pid_slot(root)];
            before = p->heap_top;
            beam_term_t hd = 0, tl = 0;
            CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
                  reason == beam_make_atom(vm.a_normal) &&
                  p->heap_top == before &&
                  beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &hd) == BEAM_OK &&
                  beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, res, &tl) == BEAM_OK &&
                  hd == beam_make_int(77) && tl == BEAM_TERM_NIL,
                  "sort/usort([X]) is zero-alloc");
            beam_vm_reset(&vm);
            CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
        }
    }

    /* 3. Tight-heap usort dedup: 200 duplicates collapse to [7] (2 words) under 3p cap */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "set 3p cap");
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w19_sort");
        beam_term_t arg = BEAM_TERM_NIL;
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_usort", 1U, &arg, NULL, 0U, &root) == BEAM_OK,
              "spawn tight-heap usort");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        CHECK(p != NULL && p->heap_cap >= 400U, "valid proc heap for tight-heap usort");
        for (uint32_t i = 0U; i < 200U; i++) {
            p->heap[2U * i] = beam_make_int(7);
            p->heap[2U * i + 1U] = (i + 1U < 200U)
                                       ? beam_make_boxed(BEAM_TT_LIST, 2U * (i + 1U))
                                       : BEAM_TERM_NIL;
        }
        p->heap_top = 400U;
        p->x[0] = beam_make_boxed(BEAM_TT_LIST, 0U);
        beam_term_t hd = 0, tl = 0;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &hd) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, res, &tl) == BEAM_OK &&
              hd == beam_make_int(7) && tl == BEAM_TERM_NIL,
              "usort reserves only deduplicated output words on tight 3p heap");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 4. grow_main/0 -> {ok, 1999}, exercises GC + 3p->4p+ growth + exit shrink */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w19_sort");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 1999) &&
          vm.stats.heap_growths >= 1U &&
          vm.stats.heap_shrinks == 1U &&
          vm.stats.heap_peak_pages >= 4U,
          "w19 grow_main exercises GC + 3p->4p+ growth + exit shrink");
    uint64_t peak_pages = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. 8 badarg traces (non-list, improper, non-tail bif1) */
    for (int i = 1; i <= 8; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w19_sort");
        CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w19_sort", "badarg_case", 1),
              "w19 badarg_case trace");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 6. 6 forged cycle cases (outer cyclic list + nested cycles inside proper outer list) */
    for (int i = 1; i <= 6; i++) {
        beam_term_t args[2] = { BEAM_TERM_NIL, beam_make_int(i) };
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w19_sort");
        CHECK(beam_vm_spawn(&vm, mod_idx, "cycle_case", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn w19 cycle_case");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        CHECK(p != NULL && p->heap_cap >= 8U, "valid proc heap for cycle injection");
        beam_term_t injected = BEAM_TERM_NIL;
        if (i <= 2) {
            /* C = [1 | C] */
            beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
            p->heap[0] = beam_make_int(1);
            p->heap[1] = cyc;
            p->heap_top = 2U;
            injected = cyc;
        } else if (i == 3) {
            /* [C, C] where C = [1 | C] */
            beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
            p->heap[0] = beam_make_int(1);
            p->heap[1] = cyc;
            p->heap[2] = cyc; p->heap[3] = beam_make_boxed(BEAM_TT_LIST, 4U);
            p->heap[4] = cyc; p->heap[5] = BEAM_TERM_NIL;
            p->heap_top = 6U;
            injected = beam_make_boxed(BEAM_TT_LIST, 2U);
        } else if (i == 4) {
            /* [T, T] where T = {T} */
            beam_term_t cyc = beam_make_boxed(BEAM_TT_TUPLE, 0U);
            p->heap[0] = 1ULL;
            p->heap[1] = cyc;
            p->heap[2] = cyc; p->heap[3] = beam_make_boxed(BEAM_TT_LIST, 4U);
            p->heap[4] = cyc; p->heap[5] = BEAM_TERM_NIL;
            p->heap_top = 6U;
            injected = beam_make_boxed(BEAM_TT_LIST, 2U);
        } else if (i == 5) {
            /* [M, M] where M = #{M => 1} */
            beam_term_t cyc = beam_make_boxed(BEAM_TT_TUPLE, 0U);
            p->heap[0] = BEAM_HDR_MAP_MAGIC | 1ULL;
            p->heap[1] = cyc;
            p->heap[2] = beam_make_int(1);
            p->heap[3] = cyc; p->heap[4] = beam_make_boxed(BEAM_TT_LIST, 5U);
            p->heap[5] = cyc; p->heap[6] = BEAM_TERM_NIL;
            p->heap_top = 7U;
            injected = beam_make_boxed(BEAM_TT_LIST, 3U);
        } else {
            /* [M, M] where M = #{1 => M} */
            beam_term_t cyc = beam_make_boxed(BEAM_TT_TUPLE, 0U);
            p->heap[0] = BEAM_HDR_MAP_MAGIC | 1ULL;
            p->heap[1] = beam_make_int(1);
            p->heap[2] = cyc;
            p->heap[3] = cyc; p->heap[4] = beam_make_boxed(BEAM_TT_LIST, 5U);
            p->heap[5] = cyc; p->heap[6] = BEAM_TERM_NIL;
            p->heap_top = 7U;
            injected = beam_make_boxed(BEAM_TT_LIST, 3U);
        }
        p->x[0] = injected;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w19_sort", "cycle_case", 2),
              "w19 forged cycle rejected with badarg");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. 2 heap_limit cases under tight 3-page cap */
    for (int i = 1; i <= 2; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "set tight 3p cap");
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w19_sort");
        CHECK(beam_vm_spawn(&vm, mod_idx, "heap_limit_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                     "w19_sort", "heap_limit_case", 1) &&
              vm.stats.heap_limit_kills == 1U,
              "w19 heap_limit_case enforces 3p cap");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. 4 unknown arities fail closed with cap_denied */
    for (int i = 1; i <= 4; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w19_sort");
        CHECK(beam_vm_spawn(&vm, mod_idx, "unknown_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "w19 unknown lists arity denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w19_sort (lists:{sort/1,usort/1}, OTP term order, 0-alloc []/[X], tight-heap dedup, grow peak=%llup, 8 badarg, 6 cyclic, 2 heap_limit, 4 cap_denied)\n",
           (unsigned long long)peak_pages);
    return 0;
}

static int test_w20_cmp_keysort(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;
    uint64_t peak_pages = 0;

    /* 1. main/0 -> {ok, 2020} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w20_cmp_keysort");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn w20 main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 2020),
          "w20 main returns {ok, 2020}");
    CHECK(vm.next_ref == 5ULL, "make_ref(x3) + monitor(x1) share monotonic next_ref");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Zero-alloc checks: make_ref/0, keysort(1, []), keysort(2, [{a}]), keysort(5, [foo]), is_lt/is_ge literal */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_make_ref", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_make_ref");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              beam_term_tag(res) == BEAM_TT_REF &&
              beam_get_ref(res) == 1ULL,
              "erlang:make_ref/0 is zero-alloc and starts at ref 1");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        beam_term_t args[2] = { beam_make_int(1), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_keysort", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn keysort []");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              res == BEAM_TERM_NIL,
              "lists:keysort(1, []) is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        beam_term_t args[2] = { beam_make_int(2), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_keysort", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn keysort [{a}]");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t a_id = 0;
        CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_id) == BEAM_OK, "intern a");
        p->heap[0] = 1ULL;
        p->heap[1] = beam_make_atom(a_id);
        p->heap[2] = beam_make_boxed(BEAM_TT_TUPLE, 0U);
        p->heap[3] = BEAM_TERM_NIL;
        p->heap_top = 4U;
        p->x[1] = beam_make_boxed(BEAM_TT_LIST, 2U);
        uint32_t before = p->heap_top;
        beam_term_t hd = 0, tl = 0;
        uint32_t ar = 0;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &hd) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, res, &tl) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, hd, &ar) == BEAM_OK &&
              ar == 1U && tl == BEAM_TERM_NIL,
              "lists:keysort(2, [{a}]) is zero-alloc and matches OTP singleton clause");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        beam_term_t arg = beam_make_int(1);
        CHECK(beam_vm_spawn(&vm, mod_idx, "is_lt_lit_check", 1U, &arg, NULL, 0U, &root) == BEAM_OK,
              "spawn is_lt_lit_check");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              res == beam_make_atom(vm.a_true),
              "is_lt against z=4 literal map is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        beam_term_t arg = beam_make_int(1);
        CHECK(beam_vm_spawn(&vm, mod_idx, "is_ge_lit_check", 1U, &arg, NULL, 0U, &root) == BEAM_OK,
              "spawn is_ge_lit_check");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              res == beam_make_atom(vm.a_false),
              "is_ge against z=4 literal tuple is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 3. Non-key cyclic payload ignored by lists:keysort(1, [{2, C}, {1, ok}]) */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        beam_term_t arg = BEAM_TERM_NIL;
        CHECK(beam_vm_spawn(&vm, mod_idx, "nonkey_cycle_ok", 1U, &arg, NULL, 0U, &root) == BEAM_OK,
              "spawn nonkey_cycle_ok");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[0] = beam_make_int(9);
        p->heap[1] = cyc;
        /* {2, C} at 2 */
        p->heap[2] = 2ULL;
        p->heap[3] = beam_make_int(2);
        p->heap[4] = cyc;
        /* {1, ok} at 5 */
        p->heap[5] = 2ULL;
        p->heap[6] = beam_make_int(1);
        p->heap[7] = beam_make_atom(vm.a_ok);
        /* [{2, C}, {1, ok}] at 8 */
        p->heap[8] = beam_make_boxed(BEAM_TT_TUPLE, 2U);
        p->heap[9] = beam_make_boxed(BEAM_TT_LIST, 10U);
        p->heap[10] = beam_make_boxed(BEAM_TT_TUPLE, 5U);
        p->heap[11] = BEAM_TERM_NIL;
        p->heap_top = 12U;
        p->x[0] = beam_make_boxed(BEAM_TT_LIST, 8U);
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == beam_make_atom(vm.a_ok),
              "keysort(1, [{2, C}, {1, ok}]) ignores non-key cyclic payload");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 4. grow_main/0 -> {ok, 2099} (GC + 3p->4p+ growth + exit shrink) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 2099) &&
          vm.stats.heap_growths >= 1U &&
          vm.stats.heap_shrinks == 1U &&
          vm.stats.heap_peak_pages >= 4U,
          "w20 grow_main exercises GC + 3p->4p+ growth + exit shrink");
    peak_pages = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. 14 badarg_case traces */
    for (int i = 1; i <= 14; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w20_cmp_keysort", "badarg_case", 1),
              "w20 badarg_case raises {badarg, Trace}");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 6. 10 forged cycle cases fail closed with badarg (never swallowed by guard fail label) */
    for (int i = 1; i <= 10; i++) {
        beam_term_t args[2] = { BEAM_TERM_NIL, beam_make_int(i) };
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        CHECK(beam_vm_spawn(&vm, mod_idx, "cycle_case", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn w20 cycle_case");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        beam_term_t injected = BEAM_TERM_NIL;
        if (i <= 7) {
            /* C = [1 | C] */
            beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
            p->heap[0] = beam_make_int(1);
            p->heap[1] = cyc;
            p->heap_top = 2U;
            injected = cyc;
        } else if (i == 8) {
            /* [{C, 1}, {C, 2}] where C = [1 | C] */
            beam_term_t cyc = beam_make_boxed(BEAM_TT_LIST, 0U);
            p->heap[0] = beam_make_int(1);
            p->heap[1] = cyc;
            p->heap[2] = 2ULL; p->heap[3] = cyc; p->heap[4] = beam_make_int(1);
            p->heap[5] = 2ULL; p->heap[6] = cyc; p->heap[7] = beam_make_int(2);
            p->heap[8] = beam_make_boxed(BEAM_TT_TUPLE, 2U);
            p->heap[9] = beam_make_boxed(BEAM_TT_LIST, 10U);
            p->heap[10] = beam_make_boxed(BEAM_TT_TUPLE, 5U);
            p->heap[11] = BEAM_TERM_NIL;
            p->heap_top = 12U;
            injected = beam_make_boxed(BEAM_TT_LIST, 8U);
        } else if (i == 9) {
            /* [{1, T}, {2, T}] where T = {T} */
            beam_term_t cyc = beam_make_boxed(BEAM_TT_TUPLE, 0U);
            p->heap[0] = 1ULL; p->heap[1] = cyc;
            p->heap[2] = 2ULL; p->heap[3] = beam_make_int(1); p->heap[4] = cyc;
            p->heap[5] = 2ULL; p->heap[6] = beam_make_int(2); p->heap[7] = cyc;
            p->heap[8] = beam_make_boxed(BEAM_TT_TUPLE, 2U);
            p->heap[9] = beam_make_boxed(BEAM_TT_LIST, 10U);
            p->heap[10] = beam_make_boxed(BEAM_TT_TUPLE, 5U);
            p->heap[11] = BEAM_TERM_NIL;
            p->heap_top = 12U;
            injected = beam_make_boxed(BEAM_TT_LIST, 8U);
        } else {
            /* Corrupt map header passed to is_lt(fail, M, #{}) */
            p->heap[0] = BEAM_HDR_MAP_MAGIC | 99ULL;
            p->heap_top = 1U;
            injected = beam_make_boxed(BEAM_TT_TUPLE, 0U);
        }
        p->x[0] = injected;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w20_cmp_keysort", "cycle_case", 2),
              "w20 forged cycle/corrupt rejected fail-closed with badarg");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. heap_limit_case under tight 3-page cap */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "set tight 3p cap");
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        CHECK(beam_vm_spawn(&vm, mod_idx, "heap_limit_case", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                     "w20_cmp_keysort", "heap_limit_case", 0) &&
              vm.stats.heap_limit_kills == 1U,
              "w20 heap_limit_case enforces 3p cap");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. 4 unknown arities fail closed with cap_denied */
    for (int i = 1; i <= 4; i++) {
        beam_term_t arg = beam_make_int(i);
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        CHECK(beam_vm_spawn(&vm, mod_idx, "unknown_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_cap_denied) && vm.stats.cap_denials == 1U,
              "w20 unknown arity denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. 61-bit next_ref exhaustion fails closed with system_limit */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w20");
        vm.next_ref = (1ULL << 61);
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_make_ref", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "system_limit",
                                     "w20_cmp_keysort", "tail_make_ref", 0),
              "make_ref/0 fails closed with system_limit at 61-bit bound");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w20_cmp_keysort (IS_LT/IS_GE + erlang:{<,>,=<,>=} term_cmp, make_ref/0, lists:keysort/2, 0-alloc, non-key cycle, grow peak=%llup, 14 badarg, 10 cyclic/corrupt, 1 heap_limit, 4 cap_denied, ref system_limit)\n",
           (unsigned long long)peak_pages);
    return 0;
}

static int test_w21_key_mon(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;
    uint64_t peak_pages = 0;

    /* 1. main/0 -> {ok, 2121}, verify all monitor slots cleared cleanly */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w21_key_mon");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn w21 main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 2121),
          "w21 main returns {ok, 2121}");
    int used_mons = 0;
    for (uint32_t i = 0U; i < BEAM_MAX_MONITORS; i++) {
        if (vm.monitors[i].used) {
            used_mons++;
        }
    }
    CHECK(used_mons == 0, "all monitor slots cleared cleanly after w21 main");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Zero-alloc checks: keydelete miss/head-hit, keytake miss, ukeysort empty/singleton, demonitor */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        uint32_t a_id = 0, b_id = 0;
        CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_id) == BEAM_OK &&
              beam_vm_intern_atom(&vm, "b", 1U, &b_id) == BEAM_OK, "intern a,b");
        beam_term_t args[3] = { beam_make_atom(a_id), beam_make_int(1), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_keydelete", 3U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn keydelete miss []");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              res == BEAM_TERM_NIL,
              "lists:keydelete miss on [] is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        uint32_t a_id = 0, b_id = 0, miss_id = 0;
        CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_id) == BEAM_OK &&
              beam_vm_intern_atom(&vm, "b", 1U, &b_id) == BEAM_OK &&
              beam_vm_intern_atom(&vm, "miss", 4U, &miss_id) == BEAM_OK, "intern atoms");
        beam_term_t args[3] = { beam_make_atom(miss_id), beam_make_int(1), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_keydelete", 3U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn keydelete miss non-empty");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        p->heap[0] = 2ULL; p->heap[1] = beam_make_atom(a_id); p->heap[2] = beam_make_int(1);
        p->heap[3] = 2ULL; p->heap[4] = beam_make_atom(b_id); p->heap[5] = beam_make_int(2);
        p->heap[6] = beam_make_boxed(BEAM_TT_TUPLE, 0U); p->heap[7] = beam_make_boxed(BEAM_TT_LIST, 8U);
        p->heap[8] = beam_make_boxed(BEAM_TT_TUPLE, 3U); p->heap[9] = BEAM_TERM_NIL;
        p->heap_top = 10U;
        p->x[2] = beam_make_boxed(BEAM_TT_LIST, 6U);
        uint32_t before = p->heap_top;
        beam_term_t hd = 0;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &hd) == BEAM_OK,
              "lists:keydelete miss on non-empty list is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        uint32_t a_id = 0, b_id = 0;
        CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_id) == BEAM_OK &&
              beam_vm_intern_atom(&vm, "b", 1U, &b_id) == BEAM_OK, "intern atoms");
        beam_term_t args[3] = { beam_make_atom(a_id), beam_make_int(1), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_keydelete", 3U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn keydelete head hit");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        p->heap[0] = 2ULL; p->heap[1] = beam_make_atom(a_id); p->heap[2] = beam_make_int(1);
        p->heap[3] = 2ULL; p->heap[4] = beam_make_atom(b_id); p->heap[5] = beam_make_int(2);
        p->heap[6] = beam_make_boxed(BEAM_TT_TUPLE, 0U); p->heap[7] = beam_make_boxed(BEAM_TT_LIST, 8U);
        p->heap[8] = beam_make_boxed(BEAM_TT_TUPLE, 3U); p->heap[9] = BEAM_TERM_NIL;
        p->heap_top = 10U;
        p->x[2] = beam_make_boxed(BEAM_TT_LIST, 6U);
        uint32_t before = p->heap_top;
        beam_term_t hd = 0, tl = 0, e0 = 0;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &hd) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, res, &tl) == BEAM_OK &&
              tl == BEAM_TERM_NIL &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, hd, 0U, &e0) == BEAM_OK &&
              e0 == beam_make_atom(b_id),
              "lists:keydelete head hit shares tail with zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        uint32_t a_id = 0;
        CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_id) == BEAM_OK, "intern a");
        beam_term_t args[3] = { beam_make_atom(a_id), beam_make_int(1), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_keytake", 3U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn keytake miss");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              res == beam_make_atom(vm.a_false),
              "lists:keytake miss is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        beam_term_t args[2] = { beam_make_int(2), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_ukeysort", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn ukeysort [{a}]");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t a_id = 0;
        CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_id) == BEAM_OK, "intern a");
        p->heap[0] = 1ULL; p->heap[1] = beam_make_atom(a_id);
        p->heap[2] = beam_make_boxed(BEAM_TT_TUPLE, 0U); p->heap[3] = BEAM_TERM_NIL;
        p->heap_top = 4U;
        p->x[1] = beam_make_boxed(BEAM_TT_LIST, 2U);
        uint32_t before = p->heap_top;
        beam_term_t hd = 0, tl = 0;
        uint32_t ar = 0;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &hd) == BEAM_OK &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, res, &tl) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, hd, &ar) == BEAM_OK &&
              ar == 1U && tl == BEAM_TERM_NIL,
              "lists:ukeysort(2, [{a}]) is zero-alloc and matches OTP singleton clause");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        /* Zero-alloc demonitor/1 and demonitor/2 via tail and bif1/bif2 */
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        beam_term_t ref = beam_make_ref(99ULL);
        CHECK(beam_vm_spawn(&vm, mod_idx, "bif1_demonitor", 1U, &ref, NULL, 0U, &root) == BEAM_OK,
              "spawn bif1_demonitor");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              res == beam_make_atom(vm.a_true),
              "bif1 erlang:demonitor/1 is zero-alloc and returns true");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        beam_term_t args[2] = { beam_make_ref(99ULL), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "bif2_demonitor", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn bif2_demonitor");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t before = p->heap_top;
        p->heap[0] = beam_make_atom(vm.a_info);
        p->heap[1] = BEAM_TERM_NIL;
        p->heap_top = 2U;
        p->x[1] = beam_make_boxed(BEAM_TT_LIST, 0U);
        before = p->heap_top;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              res == beam_make_atom(vm.a_false),
              "bif2 erlang:demonitor(Ref, [info]) is zero-alloc and returns false for unknown ref");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 3. Dynamic growth across ukeysort/keydelete/keytake */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        CHECK(beam_vm_spawn(&vm, mod_idx, "grow_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn w21 grow_main");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 2199),
              "w21 grow_main returns {ok, 2199}");
        CHECK(vm.stats.heap_growths >= 1U && vm.stats.heap_shrinks == 1U &&
              vm.stats.heap_peak_pages >= 4U,
              "w21 grow_main grew arena and shrunk on exit");
        peak_pages = vm.stats.heap_peak_pages;
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 4. Tight 3p cap: ukeysort deduplicates 140 alternating tuples to 1 with zero growth */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "cap 3p");
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        CHECK(beam_vm_spawn(&vm, mod_idx, "ukeysort_dedup_tight", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              "spawn ukeysort_dedup_tight");
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 7) &&
              vm.stats.heap_growths == 0U,
              "ukeysort dedups 140 tuples into 1 under 3p cap with zero growth");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 5. Non-key cyclic payload ignored by ukeysort */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        beam_term_t dummy_arg = BEAM_TERM_NIL;
        CHECK(beam_vm_spawn(&vm, mod_idx, "nonkey_cycle_ukeysort", 1U, &dummy_arg, NULL, 0U, &root) == BEAM_OK,
              "spawn nonkey_cycle_ukeysort");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t ok_id = vm.a_ok;
        p->heap[0] = 1ULL; p->heap[1] = beam_make_boxed(BEAM_TT_LIST, 0U); /* forged cycle C */
        p->heap[2] = 2ULL; p->heap[3] = beam_make_int(2); p->heap[4] = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[5] = 2ULL; p->heap[6] = beam_make_int(1); p->heap[7] = beam_make_atom(ok_id);
        p->heap[8] = 2ULL; p->heap[9] = beam_make_int(2); p->heap[10] = beam_make_boxed(BEAM_TT_LIST, 0U);
        p->heap[11] = beam_make_boxed(BEAM_TT_TUPLE, 2U); p->heap[12] = beam_make_boxed(BEAM_TT_LIST, 13U);
        p->heap[13] = beam_make_boxed(BEAM_TT_TUPLE, 5U); p->heap[14] = beam_make_boxed(BEAM_TT_LIST, 15U);
        p->heap[15] = beam_make_boxed(BEAM_TT_TUPLE, 8U); p->heap[16] = BEAM_TERM_NIL;
        p->heap_top = 17U;
        p->x[0] = beam_make_boxed(BEAM_TT_LIST, 11U);
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == beam_make_atom(vm.a_ok),
              "ukeysort ignores cyclic payload in non-key tuple slot");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 6. badarg traces (18 cases) */
    for (int i = 0; i < 18; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        beam_term_t arg = beam_make_int(i);
        CHECK(beam_vm_spawn(&vm, mod_idx, "badarg_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w21_key_mon", "badarg_case", 1),
              "w21 badarg_case returns {badarg, Trace}");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 7. Forged cyclic inputs fail closed with badarg (5 cases) */
    for (int i = 0; i < 5; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        beam_term_t args[2] = { beam_make_int(i), BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "cycle_case", 2U, args, NULL, 0U, &root) == BEAM_OK,
              "spawn w21 cycle_case");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        if (i == 3) {
            /* ukeysort cyclic key: [{C, 1}, {C, 2}] */
            p->heap[0] = beam_make_int(1); p->heap[1] = beam_make_boxed(BEAM_TT_LIST, 0U);
            p->heap[2] = 2ULL; p->heap[3] = beam_make_boxed(BEAM_TT_LIST, 0U); p->heap[4] = beam_make_int(1);
            p->heap[5] = 2ULL; p->heap[6] = beam_make_boxed(BEAM_TT_LIST, 0U); p->heap[7] = beam_make_int(2);
            p->heap[8] = beam_make_boxed(BEAM_TT_TUPLE, 2U); p->heap[9] = beam_make_boxed(BEAM_TT_LIST, 10U);
            p->heap[10] = beam_make_boxed(BEAM_TT_TUPLE, 5U); p->heap[11] = BEAM_TERM_NIL;
            p->heap_top = 12U;
            p->x[1] = beam_make_boxed(BEAM_TT_LIST, 8U);
        } else {
            p->heap[0] = beam_make_atom(vm.a_flush);
            p->heap[1] = beam_make_boxed(BEAM_TT_LIST, 0U);
            p->heap_top = 2U;
            p->x[1] = beam_make_boxed(BEAM_TT_LIST, 0U);
        }
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "badarg",
                                     "w21_key_mon", "cycle_case", 2),
              "w21 cyclic input fails closed with badarg");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. Tight 3p cap heap_limit for ukeysort */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_set_max_proc_pages(&vm, 3U) == BEAM_OK, "cap 3p");
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        CHECK(beam_vm_spawn(&vm, mod_idx, "heap_limit_case", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason, "heap_limit",
                                     "w21_key_mon", "heap_limit_case", 0) &&
              vm.stats.heap_limit_kills == 1U,
              "ukeysort hits heap_limit under tight 3p cap");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. Unknown arities fail closed with cap_denied (4 cases) */
    for (int i = 0; i < 4; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        beam_term_t arg = beam_make_int(i);
        CHECK(beam_vm_spawn(&vm, mod_idx, "unknown_case", 1U, &arg, NULL, 0U, &root) == BEAM_OK &&
              beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_cap_denied) &&
              vm.stats.cap_denials == 1U,
              "w21 unknown arity denied with cap_denied");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 10. Direct mailbox flush mb_save cursor integrity check */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w21");
        beam_term_t ref_t = beam_make_ref(77ULL);
        beam_term_t dummy_args[2] = { ref_t, BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_demonitor2", 2U, dummy_args, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_demonitor2");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        /* Place {'DOWN', ref_77, process, root, normal} as slot 0 and {ok, 1} as slot 1 */
        p->mb_slots[0].used = 1U;
        p->mb_slots[0].data[0] = 5ULL;
        p->mb_slots[0].data[1] = beam_make_atom(vm.a_DOWN);
        p->mb_slots[0].data[2] = ref_t;
        p->mb_slots[0].data[3] = beam_make_atom(vm.a_process);
        p->mb_slots[0].data[4] = root;
        p->mb_slots[0].data[5] = beam_make_atom(vm.a_normal);
        p->mb_slots[0].words_used = 6U;
        p->mb_slots[0].root = beam_make_boxed(BEAM_TT_TUPLE, 0U);
        p->mb_slots[0].prev = -1;
        p->mb_slots[0].next = 1;

        p->mb_slots[1].used = 1U;
        p->mb_slots[1].data[0] = beam_make_int(123);
        p->mb_slots[1].words_used = 1U;
        p->mb_slots[1].root = beam_make_int(123);
        p->mb_slots[1].prev = 0;
        p->mb_slots[1].next = -1;

        p->mb_head = 0;
        p->mb_tail = 1;
        p->mb_save = 0; /* points straight at the DOWN slot being flushed */
        p->mb_count = 2U;

        p->heap[0] = beam_make_atom(vm.a_flush);
        p->heap[1] = beam_make_boxed(BEAM_TT_LIST, 2U);
        p->heap[2] = beam_make_atom(vm.a_info);
        p->heap[3] = BEAM_TERM_NIL;
        p->heap_top = 4U;
        p->x[0] = ref_t;
        p->x[1] = beam_make_boxed(BEAM_TT_LIST, 0U);

        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              res == beam_make_atom(vm.a_false) &&
              p->mb_head == 1 && p->mb_tail == 1 && p->mb_save == 1 &&
              p->mb_count == 1U && p->mb_slots[0].used == 0U && p->mb_slots[1].prev == -1,
              "demonitor([flush, info]) advances mb_save and keeps mailbox links intact");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w21_key_mon (lists:{keydelete/3, keytake/3, ukeysort/2}, erlang:demonitor/1,2, 0-alloc, grow peak=%llup, tight dedup, non-key cycle, 18 badarg, 5 cyclic, 1 heap_limit, 4 cap_denied, mb_save flush)\n",
           (unsigned long long)peak_pages);
    return 0;
}

/* ========================================================================= */
/* Wave 22: Capability-scoped VfsScope mock + multi-process actor fixture    */
/* ========================================================================= */

#define MOCK_VFS_MAX_ENTRIES   32U
#define MOCK_VFS_MAX_FDS       16U
#define MOCK_VFS_MAX_PATH      192U
#define MOCK_VFS_MAX_DATA      1024U

typedef struct mock_vfs_entry {
    int used;
    int is_dir;
    char path[MOCK_VFS_MAX_PATH];
    uint8_t data[MOCK_VFS_MAX_DATA];
    size_t size;
} mock_vfs_entry_t;

typedef struct mock_vfs_fd {
    int used;
    int64_t fd;
    uint64_t cap;
    uint32_t rights;
    char path[MOCK_VFS_MAX_PATH];
} mock_vfs_fd_t;

typedef struct mock_vfs_ctx {
    multi_cap_ctx_t pkg;
    uint8_t log_buf[256];
    size_t log_len;
    mock_vfs_entry_t entries[MOCK_VFS_MAX_ENTRIES];
    mock_vfs_fd_t fds[MOCK_VFS_MAX_FDS];
    int64_t next_fd;
    int child_revoked;
} mock_vfs_ctx_t;

static void mock_vfs_init(mock_vfs_ctx_t *v) {
    memset(v, 0, sizeof(*v));
    v->pkg.granted = 1;
    v->pkg.next_handle = 21;
    v->next_fd = 1;
    /* Pre-provision "sub" (cap 4) and "sub/gc" (cap 5), matching os/pal_probe.fs. */
    v->entries[0].used = 1;
    v->entries[0].is_dir = 1;
    strcpy(v->entries[0].path, "sub");
    v->entries[1].used = 1;
    v->entries[1].is_dir = 1;
    strcpy(v->entries[1].path, "sub/gc");
}

static int mock_vfs_clock_ns(void *ctx, uint64_t *out_ns) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    return mock_clock_ns(&v->pkg, out_ns);
}

static int mock_vfs_get_random(void *ctx, void *buf, size_t len) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    return mock_get_random(&v->pkg, buf, len);
}

static int mock_vfs_pkg_open(void *ctx, uint64_t hi, uint64_t lo,
                             int64_t *out_handle, uint64_t *out_size) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    return mock_multi_pkg_open(&v->pkg, hi, lo, out_handle, out_size);
}

static int mock_vfs_pkg_read(void *ctx, int64_t handle, uint64_t offset,
                             void *dst, size_t len, int64_t *out_read) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    return mock_multi_pkg_read(&v->pkg, handle, offset, dst, len, out_read);
}

static int mock_vfs_pkg_close(void *ctx, int64_t handle) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    return mock_multi_pkg_close(&v->pkg, handle);
}

static int mock_vfs_write_log(void *ctx, const void *buf, size_t len, int64_t *out_written) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    if (len > sizeof(v->log_buf) - v->log_len) {
        return -BEAM_CAP_ERR_NOMEM;
    }
    if (len > 0U) {
        memcpy(v->log_buf + v->log_len, buf, len);
        v->log_len += len;
    }
    *out_written = (int64_t)len;
    return 0;
}

static int mock_vfs_resolve_cap(const mock_vfs_ctx_t *v, uint64_t cap,
                                const char **out_prefix, size_t *out_byte_quota,
                                size_t *out_entry_quota) {
    if (cap == 3ULL) {
        *out_prefix = "";
        *out_byte_quota = 65536U;
        *out_entry_quota = 32U;
        return 0;
    }
    if (cap == 4ULL) {
        if (v->child_revoked) {
            return -BEAM_CAP_ERR_REVOKED;
        }
        *out_prefix = "sub";
        *out_byte_quota = 32768U;
        *out_entry_quota = 16U;
        return 0;
    }
    if (cap == 5ULL) {
        if (v->child_revoked) {
            return -BEAM_CAP_ERR_REVOKED;
        }
        *out_prefix = "sub/gc";
        *out_byte_quota = 32U;
        *out_entry_quota = 2U;
        return 0;
    }
    return -BEAM_CAP_ERR_PERM;
}

static int mock_vfs_validate_path(const char *rel, size_t len, int allow_empty) {
    if (len == 0U) {
        return allow_empty ? 0 : -BEAM_CAP_ERR_INVAL;
    }
    if (rel == NULL || len >= 128U) {
        return -BEAM_CAP_ERR_INVAL;
    }
    if (rel[0] == '/') {
        return -BEAM_CAP_ERR_PERM;
    }
    if (rel[len - 1U] == '/') {
        return -BEAM_CAP_ERR_INVAL;
    }
    size_t pos = 0U;
    size_t depth = 0U;
    while (pos < len) {
        size_t start = pos;
        while (pos < len && rel[pos] != '/') {
            unsigned char c = (unsigned char)rel[pos];
            if (c < 32U || c >= 127U || c == '\\') {
                return -BEAM_CAP_ERR_INVAL;
            }
            pos++;
        }
        size_t slen = pos - start;
        if (slen == 0U || slen > BEAM_VFS_NAME_MAX) {
            return -BEAM_CAP_ERR_INVAL;
        }
        if (slen == 1U && rel[start] == '.') {
            return -BEAM_CAP_ERR_INVAL;
        }
        if (slen == 2U && rel[start] == '.' && rel[start + 1U] == '.') {
            return -BEAM_CAP_ERR_PERM;
        }
        if (++depth > 8U) {
            return -BEAM_CAP_ERR_INVAL;
        }
        if (pos < len) {
            pos++;
            if (pos >= len || rel[pos] == '/') {
                return -BEAM_CAP_ERR_INVAL;
            }
        }
    }
    return 0;
}

static int mock_vfs_join(const char *prefix, const char *rel, size_t rel_len,
                         char *out, size_t out_cap) {
    size_t plen = strlen(prefix);
    if (plen == 0U) {
        if (rel_len >= out_cap) {
            return -BEAM_CAP_ERR_INVAL;
        }
        if (rel_len > 0U) {
            memcpy(out, rel, rel_len);
        }
        out[rel_len] = '\0';
        return 0;
    }
    if (rel_len == 0U) {
        if (plen >= out_cap) {
            return -BEAM_CAP_ERR_INVAL;
        }
        memcpy(out, prefix, plen + 1U);
        return 0;
    }
    if (plen + 1U + rel_len >= out_cap) {
        return -BEAM_CAP_ERR_INVAL;
    }
    memcpy(out, prefix, plen);
    out[plen] = '/';
    memcpy(out + plen + 1U, rel, rel_len);
    out[plen + 1U + rel_len] = '\0';
    return 0;
}

static int mock_vfs_find_entry(const mock_vfs_ctx_t *v, const char *full) {
    for (size_t i = 0; i < MOCK_VFS_MAX_ENTRIES; i++) {
        if (v->entries[i].used && strcmp(v->entries[i].path, full) == 0) {
            return (int)i;
        }
    }
    return -1;
}

static int mock_vfs_parent_exists(const mock_vfs_ctx_t *v, const char *full) {
    const char *slash = strrchr(full, '/');
    if (slash == NULL) {
        return 1;
    }
    size_t plen = (size_t)(slash - full);
    char parent[MOCK_VFS_MAX_PATH];
    if (plen >= sizeof(parent)) {
        return 0;
    }
    memcpy(parent, full, plen);
    parent[plen] = '\0';
    int idx = mock_vfs_find_entry(v, parent);
    return idx >= 0 && v->entries[idx].is_dir;
}

static int mock_vfs_under_prefix(const char *path, const char *prefix) {
    size_t plen = strlen(prefix);
    if (plen == 0U) {
        return 1;
    }
    return strncmp(path, prefix, plen) == 0 && path[plen] == '/';
}

static void mock_vfs_usage(const mock_vfs_ctx_t *v, const char *prefix,
                           size_t *out_bytes, size_t *out_entries) {
    size_t b = 0U, e = 0U;
    for (size_t i = 0; i < MOCK_VFS_MAX_ENTRIES; i++) {
        if (v->entries[i].used && mock_vfs_under_prefix(v->entries[i].path, prefix)) {
            e++;
            if (!v->entries[i].is_dir) {
                b += v->entries[i].size;
            }
        }
    }
    *out_bytes = b;
    *out_entries = e;
}

static int mock_vfs_find_fd(const mock_vfs_ctx_t *v, uint64_t cap, int64_t fd) {
    for (size_t i = 0; i < MOCK_VFS_MAX_FDS; i++) {
        if (v->fds[i].used && v->fds[i].cap == cap && v->fds[i].fd == fd) {
            return (int)i;
        }
    }
    return -1;
}

static int mock_vfs_open(void *ctx, uint64_t cap, const char *rel, size_t len,
                         uint32_t rights, int64_t *out_fd) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    if (rights == 0U || (rights & ~3U) != 0U) return -BEAM_CAP_ERR_INVAL;
    rc = mock_vfs_validate_path(rel, len, 0);
    if (rc != 0) return rc;
    char full[MOCK_VFS_MAX_PATH];
    rc = mock_vfs_join(prefix, rel, len, full, sizeof(full));
    if (rc != 0) return rc;
    int fslot = -1;
    for (size_t i = 0; i < MOCK_VFS_MAX_FDS; i++) {
        if (!v->fds[i].used) { fslot = (int)i; break; }
    }
    if (fslot < 0) return -BEAM_CAP_ERR_NOMEM;
    int eidx = mock_vfs_find_entry(v, full);
    if (eidx >= 0) {
        if (v->entries[eidx].is_dir) return -BEAM_CAP_ERR_INVAL;
    } else {
        if ((rights & BEAM_VFS_RIGHT_WRITE) == 0U) return -BEAM_CAP_ERR_NOENT;
        if (!mock_vfs_parent_exists(v, full)) return -BEAM_CAP_ERR_NOENT;
        size_t ub = 0U, ue = 0U;
        mock_vfs_usage(v, prefix, &ub, &ue);
        if (ue + 1U > equota) return -BEAM_CAP_ERR_NOMEM;
        int eslot = -1;
        for (size_t i = 0; i < MOCK_VFS_MAX_ENTRIES; i++) {
            if (!v->entries[i].used) { eslot = (int)i; break; }
        }
        if (eslot < 0) return -BEAM_CAP_ERR_NOMEM;
        v->entries[eslot].used = 1;
        v->entries[eslot].is_dir = 0;
        strcpy(v->entries[eslot].path, full);
        v->entries[eslot].size = 0U;
    }
    int64_t fd = v->next_fd++;
    v->fds[fslot].used = 1;
    v->fds[fslot].fd = fd;
    v->fds[fslot].cap = cap;
    v->fds[fslot].rights = rights;
    strcpy(v->fds[fslot].path, full);
    *out_fd = fd;
    return 0;
}

static int mock_vfs_read(void *ctx, uint64_t cap, int64_t fd, uint64_t off,
                         void *dst, size_t len, int64_t *out_read) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    int fslot = mock_vfs_find_fd(v, cap, fd);
    if (fslot < 0) return -BEAM_CAP_ERR_NOENT;
    if ((v->fds[fslot].rights & BEAM_VFS_RIGHT_READ) == 0U) return -BEAM_CAP_ERR_PERM;
    int eidx = mock_vfs_find_entry(v, v->fds[fslot].path);
    if (eidx < 0 || v->entries[eidx].is_dir) return -BEAM_CAP_ERR_NOENT;
    if (off > (uint64_t)v->entries[eidx].size) return -BEAM_CAP_ERR_INVAL;
    size_t avail = v->entries[eidx].size - (size_t)off;
    size_t n = (len < avail) ? len : avail;
    if (n > 0U) {
        memcpy(dst, v->entries[eidx].data + off, n);
    }
    *out_read = (int64_t)n;
    return 0;
}

static int mock_vfs_write(void *ctx, uint64_t cap, int64_t fd, uint64_t off,
                          const void *src, size_t len, int64_t *out_written) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    int fslot = mock_vfs_find_fd(v, cap, fd);
    if (fslot < 0) return -BEAM_CAP_ERR_NOENT;
    if ((v->fds[fslot].rights & BEAM_VFS_RIGHT_WRITE) == 0U) return -BEAM_CAP_ERR_PERM;
    int eidx = mock_vfs_find_entry(v, v->fds[fslot].path);
    if (eidx < 0 || v->entries[eidx].is_dir) return -BEAM_CAP_ERR_NOENT;
    if (off > MOCK_VFS_MAX_DATA || len > MOCK_VFS_MAX_DATA - (size_t)off) {
        return -BEAM_CAP_ERR_NOMEM;
    }
    size_t end_pos = (size_t)off + len;
    size_t new_size = (end_pos > v->entries[eidx].size) ? end_pos : v->entries[eidx].size;
    size_t ub = 0U, ue = 0U;
    mock_vfs_usage(v, prefix, &ub, &ue);
    if (ub - v->entries[eidx].size + new_size > bquota) {
        return -BEAM_CAP_ERR_NOMEM;
    }
    if (len > 0U) {
        memcpy(v->entries[eidx].data + off, src, len);
    }
    v->entries[eidx].size = new_size;
    *out_written = (int64_t)len;
    return 0;
}

static int mock_vfs_stat(void *ctx, uint64_t cap, const char *rel, size_t len,
                         beam_vfs_stat_t *out_stat) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    rc = mock_vfs_validate_path(rel, len, 1);
    if (rc != 0) return rc;
    char full[MOCK_VFS_MAX_PATH];
    rc = mock_vfs_join(prefix, rel, len, full, sizeof(full));
    if (rc != 0) return rc;
    if (full[0] == '\0') {
        out_stat->is_dir = 1U;
        out_stat->reserved = 0U;
        out_stat->size = 0;
        return 0;
    }
    int eidx = mock_vfs_find_entry(v, full);
    if (eidx < 0) return -BEAM_CAP_ERR_NOENT;
    out_stat->is_dir = (uint32_t)v->entries[eidx].is_dir;
    out_stat->reserved = 0U;
    out_stat->size = v->entries[eidx].is_dir ? 0 : (int64_t)v->entries[eidx].size;
    return 0;
}

static int mock_vfs_close(void *ctx, uint64_t cap, int64_t fd) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    int fslot = mock_vfs_find_fd(v, cap, fd);
    if (fslot < 0) return -BEAM_CAP_ERR_NOENT;
    memset(&v->fds[fslot], 0, sizeof(v->fds[fslot]));
    return 0;
}

static int mock_vfs_unlink(void *ctx, uint64_t cap, const char *rel, size_t len) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    rc = mock_vfs_validate_path(rel, len, 0);
    if (rc != 0) return rc;
    char full[MOCK_VFS_MAX_PATH];
    rc = mock_vfs_join(prefix, rel, len, full, sizeof(full));
    if (rc != 0) return rc;
    int eidx = mock_vfs_find_entry(v, full);
    if (eidx < 0) return -BEAM_CAP_ERR_NOENT;
    if (v->entries[eidx].is_dir) return -BEAM_CAP_ERR_INVAL;
    memset(&v->entries[eidx], 0, sizeof(v->entries[eidx]));
    return 0;
}

static int mock_vfs_mkdir(void *ctx, uint64_t cap, const char *rel, size_t len) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    rc = mock_vfs_validate_path(rel, len, 0);
    if (rc != 0) return rc;
    char full[MOCK_VFS_MAX_PATH];
    rc = mock_vfs_join(prefix, rel, len, full, sizeof(full));
    if (rc != 0) return rc;
    if (mock_vfs_find_entry(v, full) >= 0) return -BEAM_CAP_ERR_PERM;
    if (!mock_vfs_parent_exists(v, full)) return -BEAM_CAP_ERR_NOENT;
    size_t ub = 0U, ue = 0U;
    mock_vfs_usage(v, prefix, &ub, &ue);
    if (ue + 1U > equota) return -BEAM_CAP_ERR_NOMEM;
    int eslot = -1;
    for (size_t i = 0; i < MOCK_VFS_MAX_ENTRIES; i++) {
        if (!v->entries[i].used) { eslot = (int)i; break; }
    }
    if (eslot < 0) return -BEAM_CAP_ERR_NOMEM;
    v->entries[eslot].used = 1;
    v->entries[eslot].is_dir = 1;
    strcpy(v->entries[eslot].path, full);
    return 0;
}

static int mock_vfs_list(void *ctx, uint64_t cap, const char *rel, size_t len,
                         beam_vfs_dirent_t *out_entries, size_t max_entries,
                         uint64_t *out_count, uint64_t *out_total) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    rc = mock_vfs_validate_path(rel, len, 1);
    if (rc != 0) return rc;
    char full[MOCK_VFS_MAX_PATH];
    rc = mock_vfs_join(prefix, rel, len, full, sizeof(full));
    if (rc != 0) return rc;
    if (full[0] != '\0') {
        int dir_idx = mock_vfs_find_entry(v, full);
        if (dir_idx < 0) return -BEAM_CAP_ERR_NOENT;
        if (!v->entries[dir_idx].is_dir) return -BEAM_CAP_ERR_INVAL;
    }
    uint64_t total = 0ULL, count = 0ULL;
    size_t flen = strlen(full);
    for (size_t i = 0; i < MOCK_VFS_MAX_ENTRIES; i++) {
        if (!v->entries[i].used) continue;
        const char *p = v->entries[i].path;
        const char *child = NULL;
        if (flen == 0U) {
            child = p;
        } else if (strncmp(p, full, flen) == 0 && p[flen] == '/') {
            child = p + flen + 1U;
        } else {
            continue;
        }
        if (child[0] == '\0' || strchr(child, '/') != NULL) {
            continue;
        }
        total++;
        if (count < max_entries) {
            size_t nlen = strlen(child);
            if (nlen > BEAM_VFS_NAME_MAX) nlen = BEAM_VFS_NAME_MAX;
            memset(&out_entries[count], 0, sizeof(out_entries[count]));
            out_entries[count].is_dir = (uint32_t)v->entries[i].is_dir;
            out_entries[count].name_len = (uint32_t)nlen;
            out_entries[count].size = v->entries[i].is_dir ? 0 : (int64_t)v->entries[i].size;
            memcpy(out_entries[count].name, child, nlen);
            count++;
        }
    }
    if (out_count != NULL) *out_count = count;
    if (out_total != NULL) *out_total = total;
    return 0;
}

static int mock_vfs_revoke(void *ctx, uint64_t cap) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    if (cap != 4ULL) return -BEAM_CAP_ERR_PERM;
    v->child_revoked = 1;
    return 0;
}

static int mock_vfs_rename(void *ctx, uint64_t cap,
                           const char *old_rel, size_t old_len,
                           const char *new_rel, size_t new_len) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    rc = mock_vfs_validate_path(old_rel, old_len, 0);
    if (rc != 0) return rc;
    rc = mock_vfs_validate_path(new_rel, new_len, 0);
    if (rc != 0) return rc;
    char old_full[MOCK_VFS_MAX_PATH], new_full[MOCK_VFS_MAX_PATH];
    rc = mock_vfs_join(prefix, old_rel, old_len, old_full, sizeof(old_full));
    if (rc != 0) return rc;
    rc = mock_vfs_join(prefix, new_rel, new_len, new_full, sizeof(new_full));
    if (rc != 0) return rc;
    int eidx = mock_vfs_find_entry(v, old_full);
    if (eidx < 0) return -BEAM_CAP_ERR_NOENT;
    if (mock_vfs_find_entry(v, new_full) >= 0) return -BEAM_CAP_ERR_PERM;
    if (!mock_vfs_parent_exists(v, new_full)) return -BEAM_CAP_ERR_NOENT;
    strcpy(v->entries[eidx].path, new_full);
    return 0;
}

static int mock_vfs_truncate(void *ctx, uint64_t cap, int64_t fd, uint64_t new_size) {
    mock_vfs_ctx_t *v = (mock_vfs_ctx_t *)ctx;
    const char *prefix = NULL;
    size_t bquota = 0U, equota = 0U;
    int rc = mock_vfs_resolve_cap(v, cap, &prefix, &bquota, &equota);
    if (rc != 0) return rc;
    int fslot = mock_vfs_find_fd(v, cap, fd);
    if (fslot < 0) return -BEAM_CAP_ERR_NOENT;
    if ((v->fds[fslot].rights & BEAM_VFS_RIGHT_WRITE) == 0U) return -BEAM_CAP_ERR_PERM;
    int eidx = mock_vfs_find_entry(v, v->fds[fslot].path);
    if (eidx < 0 || v->entries[eidx].is_dir) return -BEAM_CAP_ERR_NOENT;
    if (new_size > MOCK_VFS_MAX_DATA) return -BEAM_CAP_ERR_NOMEM;
    size_t ub = 0U, ue = 0U;
    mock_vfs_usage(v, prefix, &ub, &ue);
    if (ub - v->entries[eidx].size + (size_t)new_size > bquota) {
        return -BEAM_CAP_ERR_NOMEM;
    }
    if ((size_t)new_size > v->entries[eidx].size) {
        memset(v->entries[eidx].data + v->entries[eidx].size, 0,
               (size_t)new_size - v->entries[eidx].size);
    }
    v->entries[eidx].size = (size_t)new_size;
    return 0;
}

static int mock_vfs_open_fd_count(const mock_vfs_ctx_t *v) {
    int n = 0;
    for (size_t i = 0; i < MOCK_VFS_MAX_FDS; i++) {
        if (v->fds[i].used) n++;
    }
    return n;
}

static int test_w22_vfs_actors(const uint8_t *beam, size_t len) {
    host_alloc_ctx_t actx = {0};
    mock_vfs_ctx_t vctx;
    mock_vfs_init(&vctx);
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {
        &vctx,
        mock_vfs_clock_ns,
        mock_vfs_get_random,
        mock_vfs_pkg_open,
        mock_vfs_pkg_read,
        mock_vfs_pkg_close,
        mock_vfs_write_log,
        mock_vfs_open,
        mock_vfs_read,
        mock_vfs_write,
        mock_vfs_stat,
        mock_vfs_close,
        mock_vfs_unlink,
        mock_vfs_mkdir,
        mock_vfs_list,
        mock_vfs_revoke,
        mock_vfs_rename,
        mock_vfs_truncate
    };
    static beam_vm_t vm;
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0U;

    /* 1. main/0: Packages/1 hello+config -> spawned monitored workers -> VfsScope report */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w22_vfs_actors.beam");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn w22 main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK, "run w22 main");
    CHECK(reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 2222) &&
          vm.stats.spawns == 3U &&
          vm.stats.messages_sent >= 4U &&
          vm.stats.cap_pkg_bin_calls == 2U &&
          vm.stats.cap_pkg_read_calls == 2U &&
          vm.stats.cap_pkg_close_calls == 2U &&
          vm.stats.vfs_mkdir_calls == 1U &&
          vm.stats.vfs_open_calls == 3U &&
          vm.stats.vfs_write_calls == 1U &&
          vm.stats.vfs_read_calls == 3U &&
          vm.stats.vfs_list_calls == 1U &&
          vm.stats.vfs_rename_calls == 1U &&
          vm.stats.vfs_truncate_calls == 1U &&
          vm.stats.vfs_stat_calls == 2U &&
          vm.stats.vfs_close_calls == 3U &&
          vm.stats.cap_log_calls == 1U &&
          vm.stats.cap_denials >= 2U,
          "w22 main returns {ok, 2222} with exact VFS & actor stats");
    int ridx = mock_vfs_find_entry(&vctx, "beam_out/report.txt");
    CHECK(ridx >= 0 && !vctx.entries[ridx].is_dir &&
          vctx.entries[ridx].size == 21U &&
          memcmp(vctx.entries[ridx].data, "HELLO=from-packages-1", 21U) == 0,
          "truncated report.txt bytes match exact HELLO=from-packages-1");
    CHECK(mock_vfs_find_entry(&vctx, "beam_out/report.tmp") < 0,
          "report.tmp no longer exists after rename");
    CHECK(vctx.log_len == 12U && memcmp(vctx.log_buf, "beam w22 ok\n", 12U) == 0,
          "log_cap captured exact beam w22 ok\\n");
    CHECK(mock_vfs_open_fd_count(&vctx) == 0, "zero leaked VFS fds after main");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. neg_eperm/0: bad caps, traversal, abs path, truncate cap mismatch */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w22");
    CHECK(beam_vm_spawn(&vm, mod_idx, "neg_eperm", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "eperm_ok") &&
          vm.stats.cap_denials >= 5U,
          "w22 neg_eperm returns {ok, eperm_ok}");
    CHECK(mock_vfs_open_fd_count(&vctx) == 0, "zero leaked VFS fds after neg_eperm");
    beam_vm_reset(&vm);

    /* 3. neg_enoent/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w22");
    CHECK(beam_vm_spawn(&vm, mod_idx, "neg_enoent", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "enoent_ok"),
          "w22 neg_enoent returns {ok, enoent_ok}");
    beam_vm_reset(&vm);

    /* 4. neg_enomem/0 (grandchild cap 5 32-byte quota exceeded) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w22");
    CHECK(beam_vm_spawn(&vm, mod_idx, "neg_enomem", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "enomem_ok"),
          "w22 neg_enomem returns {ok, enomem_ok}");
    beam_vm_reset(&vm);

    /* 5. neg_ebadf/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w22");
    CHECK(beam_vm_spawn(&vm, mod_idx, "neg_ebadf", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "ebadf_ok"),
          "w22 neg_ebadf returns {ok, ebadf_ok}");
    beam_vm_reset(&vm);

    /* 6. test_unlink/0 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w22");
    CHECK(beam_vm_spawn(&vm, mod_idx, "test_unlink", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "unlink_ok") &&
          vm.stats.vfs_unlink_calls == 1U,
          "w22 test_unlink returns {ok, unlink_ok}");
    beam_vm_reset(&vm);

    /* 7. test_child_cap/0 (write via cap 4, read via cap 3 at sub/child.txt) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w22");
    CHECK(beam_vm_spawn(&vm, mod_idx, "test_child_cap", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "child_ok"),
          "w22 test_child_cap returns {ok, child_ok}");
    beam_vm_reset(&vm);

    /* 8. neg_revoke/0 (revoke cap 4 cascades to grandchild cap 5) */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w22");
    CHECK(beam_vm_spawn(&vm, mod_idx, "neg_revoke", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_atom_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, "revoke_ok") &&
          vm.stats.vfs_revoke_calls == 1U,
          "w22 neg_revoke returns {ok, revoke_ok}");
    beam_vm_reset(&vm);

    /* 9. neg_unknown/0 -> cap_denied */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w22");
    CHECK(beam_vm_spawn(&vm, mod_idx, "neg_unknown", 0U, NULL, NULL, 0U, &root) == BEAM_OK &&
          beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_cap_denied) &&
          vm.stats.cap_denials == 1U,
          "w22 unknown rbt_vfs function fails closed with cap_denied");
    beam_vm_reset(&vm);
    CHECK(mock_vfs_open_fd_count(&vctx) == 0, "zero leaked VFS fds total");
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    printf("PASS: test_w22_vfs_actors (all 11 VFS syscalls, hello+config actors, eperm/enoent/enomem/ebadf/revoked/cap_denied, 0 leaked fds)\n");
    return 0;
}

static int check_w23_badmap(const beam_vm_t *vm, const beam_term_t *buf, uint32_t words,
                            beam_term_t reason, const char *mod_name,
                            const char *fun_name, int64_t arity) {
    uint32_t rar = 0U, tar = 0U;
    beam_term_t inner = 0, tag = 0, trace = 0, top = 0;
    if (beam_buf_tuple_arity(buf, words, reason, &rar) != BEAM_OK || rar != 2U) {
        return 0;
    }
    if (beam_buf_tuple_elem(buf, words, reason, 0U, &inner) != BEAM_OK ||
        beam_buf_tuple_elem(buf, words, reason, 1U, &trace) != BEAM_OK) {
        return 0;
    }
    if (beam_buf_tuple_arity(buf, words, inner, &tar) != BEAM_OK || tar != 2U ||
        beam_buf_tuple_elem(buf, words, inner, 0U, &tag) != BEAM_OK ||
        !atom_eq_cstr(vm, tag, "badmap")) {
        return 0;
    }
    if (beam_buf_list_hd(buf, words, trace, &top) != BEAM_OK ||
        !check_mfa_tuple(vm, buf, words, top, mod_name, fun_name, arity)) {
        return 0;
    }
    return 1;
}

static int test_w23_maps_keymerge(const uint8_t *beam, size_t len) {
    static beam_vm_t vm;
    host_alloc_ctx_t actx = {0};
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = {0};
    beam_term_t reason = 0, res = 0, root = 0;
    beam_term_t buf[BEAM_MSG_MAX_WORDS];
    uint32_t mod_idx = 0;

    /* 1. main/0 -> {ok, 2323} */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "load w23_maps_keymerge");
    CHECK(beam_vm_spawn(&vm, mod_idx, "main", 0U, NULL, NULL, 0U, &root) == BEAM_OK, "spawn w23 main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 2323),
          "w23 main returns {ok, 2323}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Zero-alloc check: maps:intersect/2 with empty map */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
        beam_term_t dargs[2] = { BEAM_TERM_NIL, BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_intersect", 2U, dargs, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_intersect");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t a_id = 0;
        CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_id) == BEAM_OK, "intern a");
        p->heap[0] = BEAM_HDR_MAP_MAGIC | 0ULL;
        p->heap[1] = BEAM_HDR_MAP_MAGIC | 1ULL;
        p->heap[2] = beam_make_atom(a_id);
        p->heap[3] = beam_make_int(1);
        p->heap_top = 4U;
        p->x[0] = beam_make_boxed(BEAM_TT_TUPLE, 0U);
        p->x[1] = beam_make_boxed(BEAM_TT_TUPLE, 1U);
        uint32_t before = p->heap_top;
        uint32_t sz = 99U;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before &&
              beam_buf_map_size(buf, BEAM_MSG_MAX_WORDS, res, &sz) == BEAM_OK &&
              sz == 0U,
              "maps:intersect(#{}, #{a=>1}) is zero-alloc");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 3. Tail-sharing check: lists:keymerge(1, [{1, a}], [{2, b}, {3, c}]) allocates 1 cons cell (2 words) */
    {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
        beam_term_t dargs[3] = { beam_make_int(1), BEAM_TERM_NIL, BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, "tail_keymerge", 3U, dargs, NULL, 0U, &root) == BEAM_OK,
              "spawn tail_keymerge");
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        uint32_t a_id = 0, b_id = 0, c_id = 0;
        CHECK(beam_vm_intern_atom(&vm, "a", 1U, &a_id) == BEAM_OK &&
              beam_vm_intern_atom(&vm, "b", 1U, &b_id) == BEAM_OK &&
              beam_vm_intern_atom(&vm, "c", 1U, &c_id) == BEAM_OK, "intern a,b,c");
        p->heap[0] = 2ULL; p->heap[1] = beam_make_int(1); p->heap[2] = beam_make_atom(a_id);
        p->heap[3] = 2ULL; p->heap[4] = beam_make_int(2); p->heap[5] = beam_make_atom(b_id);
        p->heap[6] = 2ULL; p->heap[7] = beam_make_int(3); p->heap[8] = beam_make_atom(c_id);
        p->heap[9] = beam_make_boxed(BEAM_TT_TUPLE, 0U); p->heap[10] = BEAM_TERM_NIL;
        p->heap[11] = beam_make_boxed(BEAM_TT_TUPLE, 3U); p->heap[12] = beam_make_boxed(BEAM_TT_LIST, 13U);
        p->heap[13] = beam_make_boxed(BEAM_TT_TUPLE, 6U); p->heap[14] = BEAM_TERM_NIL;
        p->heap_top = 15U;
        p->x[0] = beam_make_int(1);
        p->x[1] = beam_make_boxed(BEAM_TT_LIST, 9U);
        p->x[2] = beam_make_boxed(BEAM_TT_LIST, 11U);
        uint32_t before = p->heap_top;
        beam_term_t tl = 0, hd = 0, k = 0;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_normal) &&
              p->heap_top == before + 2U &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, res, &hd) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, hd, 0U, &k) == BEAM_OK &&
              k == beam_make_int(1) &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, res, &tl) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, tl, &hd) == BEAM_OK &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, hd, 0U, &k) == BEAM_OK &&
              k == beam_make_int(2),
              "lists:keymerge shares leftover tail (allocates 2 words only)");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 4. GC + dynamic arena growth inside maps:merge_with/3 */
    uint64_t grow_peak = 0U;
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_merge_with", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn grow_merge_with");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 396) &&
          vm.stats.gc_runs >= 1U &&
          vm.stats.heap_growths >= 1U &&
          vm.stats.heap_shrinks >= 1U,
          "grow_merge_with triggers GC+growth+shrink and returns {ok, 396}");
    grow_peak = vm.stats.heap_peak_pages;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 5. GC + dynamic arena growth before lists:keymerge/3 + ukeymerge/3 */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
    CHECK(beam_vm_spawn(&vm, mod_idx, "grow_keymerge", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn grow_keymerge");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 2324) &&
          vm.stats.gc_runs >= 1U,
          "grow_keymerge triggers GC and returns {ok, 2324}");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 6. Reduction preemption inside maps:merge_with/3 */
    uint64_t preempt_yields = 0U;
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
    CHECK(beam_vm_spawn(&vm, mod_idx, "preempt_main", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn preempt_main");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          reason == beam_make_atom(vm.a_normal) &&
          is_ok_int_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, res, 8) &&
          vm.stats.yields >= 1U,
          "preempt_main yields across maps:merge_with/3 and receives {ok, 8}");
    preempt_yields = vm.stats.yields;
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 7. badmap checks (6) */
    const struct {
        const char *fn;
        const char *bif;
        int64_t arity;
    } badmaps[] = {
        { "badmap_intersect1", "intersect", 2 },
        { "badmap_intersect2", "intersect", 2 },
        { "badmap_merge_with1", "merge_with", 3 },
        { "badmap_merge_with2", "merge_with", 3 },
        { "badmap_intersect_with1", "intersect_with", 3 },
        { "badmap_intersect_with2", "intersect_with", 3 },
    };
    for (size_t i = 0; i < sizeof(badmaps) / sizeof(badmaps[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
        CHECK(beam_vm_spawn(&vm, mod_idx, badmaps[i].fn, 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              badmaps[i].fn);
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_w23_badmap(&vm, buf, BEAM_MSG_MAX_WORDS, reason,
                               "w23_maps_keymerge", badmaps[i].fn, 0),
              badmaps[i].fn);
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 8. badarg checks (11) */
    const char *badargs[] = {
        "badarg_merge_with_nonfun",
        "badarg_merge_with_badarity",
        "badarg_merge_with_nontail",
        "badarg_intersect_with_nonfun",
        "badarg_intersect_with_badarity",
        "badarg_intersect_with_nontail",
        "badarg_keymerge_pos0",
        "badarg_keymerge_atompos",
        "badarg_keymerge_nontuple",
        "badarg_keymerge_short",
        "badarg_ukeymerge_nontuple",
    };
    for (size_t i = 0; i < sizeof(badargs) / sizeof(badargs[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
        CHECK(beam_vm_spawn(&vm, mod_idx, badargs[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              badargs[i]);
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason,
                                     "badarg", "w23_maps_keymerge", badargs[i], 0),
              badargs[i]);
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 9. Forged cyclic list rejection for lists:keymerge/3 and lists:ukeymerge/3 */
    const char *cyc_fns[2] = { "tail_keymerge", "tail_ukeymerge" };
    for (int i = 0; i < 2; i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
        beam_term_t dargs[3] = { beam_make_int(1), BEAM_TERM_NIL, BEAM_TERM_NIL };
        CHECK(beam_vm_spawn(&vm, mod_idx, cyc_fns[i], 3U, dargs, NULL, 0U, &root) == BEAM_OK,
              cyc_fns[i]);
        beam_proc_t *p = vm.procs[beam_pid_slot(root)];
        p->heap[0] = 2ULL; p->heap[1] = beam_make_int(1); p->heap[2] = beam_make_int(2);
        p->heap[3] = beam_make_boxed(BEAM_TT_TUPLE, 0U);
        p->heap[4] = beam_make_boxed(BEAM_TT_LIST, 3U); /* self-cycle */
        p->heap_top = 5U;
        p->x[0] = beam_make_int(1);
        p->x[1] = beam_make_boxed(BEAM_TT_LIST, 3U);
        p->x[2] = BEAM_TERM_NIL;
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason,
                                     "badarg", "w23_maps_keymerge", cyc_fns[i], 3),
              "cyclic list rejected by keymerge/ukeymerge");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 10. Combiner crash stacktraces preserve {maps, merge_with|intersect_with, 3} */
    const struct {
        const char *fn;
        const char *hof;
    } crashes[] = {
        { "fun_crash_merge_with", "merge_with" },
        { "fun_crash_intersect_with", "intersect_with" },
    };
    for (size_t i = 0; i < sizeof(crashes) / sizeof(crashes[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
        CHECK(beam_vm_spawn(&vm, mod_idx, crashes[i].fn, 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              crashes[i].fn);
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK,
              crashes[i].fn);
        uint32_t rar = 0U, far = 0U;
        beam_term_t tag = 0, trace = 0, f0 = 0, f1 = 0, tl = 0;
        CHECK(beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, reason, &rar) == BEAM_OK && rar == 2U &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 0U, &tag) == BEAM_OK &&
              atom_eq_cstr(&vm, tag, "badmatch") &&
              beam_buf_tuple_elem(buf, BEAM_MSG_MAX_WORDS, reason, 1U, &trace) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, trace, &f0) == BEAM_OK &&
              beam_buf_tuple_arity(buf, BEAM_MSG_MAX_WORDS, f0, &far) == BEAM_OK && far == 3U &&
              beam_buf_list_tl(buf, BEAM_MSG_MAX_WORDS, trace, &tl) == BEAM_OK &&
              beam_buf_list_hd(buf, BEAM_MSG_MAX_WORDS, tl, &f1) == BEAM_OK &&
              check_mfa_tuple(&vm, buf, BEAM_MSG_MAX_WORDS, f1, "maps", crashes[i].hof, 3),
              "combiner crash stacktrace preserves {maps, HOF, 3}");
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    /* 11. merge_with exceeding BEAM_MAP_MAX_PAIRS (32) raises system_limit */
    beam_vm_init(&vm, aops, cops);
    CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
    CHECK(beam_vm_spawn(&vm, mod_idx, "merge_with_syslimit", 0U, NULL, NULL, 0U, &root) == BEAM_OK,
          "spawn merge_with_syslimit");
    CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          beam_vm_copy_exit_reason(&vm, root, &reason, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
          check_crash_reason_mfa(&vm, buf, BEAM_MSG_MAX_WORDS, reason,
                                 "system_limit", "w23_maps_keymerge", "merge_with_syslimit", 0),
          "merge_with_syslimit raises system_limit");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 12. Unknown arities fail closed with cap_denied */
    const char *denied_fns[] = {
        "unknown_maps_intersect3",
        "unknown_maps_merge_with2",
        "unknown_lists_keymerge2",
        "unknown_lists_ukeymerge2",
    };
    for (size_t i = 0; i < sizeof(denied_fns) / sizeof(denied_fns[0]); i++) {
        beam_vm_init(&vm, aops, cops);
        CHECK(beam_vm_load_module(&vm, beam, len, &mod_idx) == BEAM_OK, "reload w23");
        CHECK(beam_vm_spawn(&vm, mod_idx, denied_fns[i], 0U, NULL, NULL, 0U, &root) == BEAM_OK,
              denied_fns[i]);
        CHECK(beam_vm_run(&vm, 0U, root, &reason, &res, buf, BEAM_MSG_MAX_WORDS) == BEAM_OK &&
              reason == beam_make_atom(vm.a_cap_denied) &&
              vm.stats.cap_denials == 1U,
              denied_fns[i]);
        beam_vm_reset(&vm);
        CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");
    }

    printf("PASS: test_w23_maps_keymerge (maps:{intersect/2,merge_with/3,intersect_with/3}, lists:{keymerge/3,ukeymerge/3}, 0-alloc, tail-share, grow peak=%llup, preempt yields=%llu, 6 badmap, 11 badarg, 2 cyclic, 2 crash traces, system_limit, 4 cap_denied)\n",
           (unsigned long long)grow_peak, (unsigned long long)preempt_yields);
    return 0;
}

int main(int argc, char **argv) {
    if (argc != 2) {
        fprintf(stderr, "usage: %s <beam-fixture-dir>\n", argv[0]);
        return 2;
    }

    char path[512];
    size_t pp_len = 0, sr_len = 0, sv_len = 0, cp_len = 0, w2_len = 0, gc_len = 0;
    size_t ls_len = 0, lf_len = 0, ld_len = 0, w3_len = 0, w4_len = 0, wg_len = 0;
    size_t wm_len = 0, wc_len = 0, w6m_len = 0, w7m_len = 0, w9m_len = 0, w10_len = 0, w11_len = 0, w12_len = 0, w13_len = 0, w14_len = 0, w15_len = 0, w16_len = 0, w17_len = 0, w18_len = 0, w19_len = 0, w20_len = 0, w21_len = 0, w22_len = 0, w23_len = 0;

    snprintf(path, sizeof(path), "%s/ping_pong.beam", argv[1]);
    uint8_t *pp = load_file(path, &pp_len);
    snprintf(path, sizeof(path), "%s/selective_recv.beam", argv[1]);
    uint8_t *sr = load_file(path, &sr_len);
    snprintf(path, sizeof(path), "%s/supervision.beam", argv[1]);
    uint8_t *sv = load_file(path, &sv_len);
    snprintf(path, sizeof(path), "%s/caps.beam", argv[1]);
    uint8_t *cp = load_file(path, &cp_len);
    snprintf(path, sizeof(path), "%s/w2_features.beam", argv[1]);
    uint8_t *w2 = load_file(path, &w2_len);
    snprintf(path, sizeof(path), "%s/gc_stress.beam", argv[1]);
    uint8_t *gc = load_file(path, &gc_len);
    snprintf(path, sizeof(path), "%s/w3_litt_stored.beam", argv[1]);
    uint8_t *ls = load_file(path, &ls_len);
    snprintf(path, sizeof(path), "%s/w3_litt_fixed.beam", argv[1]);
    uint8_t *lf = load_file(path, &lf_len);
    snprintf(path, sizeof(path), "%s/w3_litt_dynamic.beam", argv[1]);
    uint8_t *ld = load_file(path, &ld_len);
    snprintf(path, sizeof(path), "%s/w3_features.beam", argv[1]);
    uint8_t *w3 = load_file(path, &w3_len);
    snprintf(path, sizeof(path), "%s/w4_features.beam", argv[1]);
    uint8_t *w4 = load_file(path, &w4_len);
    snprintf(path, sizeof(path), "%s/w4_arena_grow.beam", argv[1]);
    uint8_t *wg = load_file(path, &wg_len);
    snprintf(path, sizeof(path), "%s/w5_maps.beam", argv[1]);
    uint8_t *wm = load_file(path, &wm_len);
    snprintf(path, sizeof(path), "%s/w5_caps.beam", argv[1]);
    uint8_t *wc = load_file(path, &wc_len);
    snprintf(path, sizeof(path), "%s/w6_maps.beam", argv[1]);
    uint8_t *w6m = load_file(path, &w6m_len);
    snprintf(path, sizeof(path), "%s/w7_maps_stdlib.beam", argv[1]);
    uint8_t *w7m = load_file(path, &w7m_len);
    snprintf(path, sizeof(path), "%s/w9_maps_extra.beam", argv[1]);
    uint8_t *w9m = load_file(path, &w9m_len);
    snprintf(path, sizeof(path), "%s/w10_maps_lists.beam", argv[1]);
    uint8_t *w10 = load_file(path, &w10_len);
    snprintf(path, sizeof(path), "%s/w11_lists_extra.beam", argv[1]);
    uint8_t *w11 = load_file(path, &w11_len);
    snprintf(path, sizeof(path), "%s/w12_lists_hof.beam", argv[1]);
    uint8_t *w12 = load_file(path, &w12_len);
    snprintf(path, sizeof(path), "%s/w13_lists_hof2.beam", argv[1]);
    uint8_t *w13 = load_file(path, &w13_len);
    snprintf(path, sizeof(path), "%s/w14_maps_hof.beam", argv[1]);
    uint8_t *w14 = load_file(path, &w14_len);
    snprintf(path, sizeof(path), "%s/w15_hof_extra.beam", argv[1]);
    uint8_t *w15 = load_file(path, &w15_len);
    snprintf(path, sizeof(path), "%s/w16_lists_more.beam", argv[1]);
    uint8_t *w16 = load_file(path, &w16_len);
    snprintf(path, sizeof(path), "%s/w17_lists_util.beam", argv[1]);
    uint8_t *w17 = load_file(path, &w17_len);
    snprintf(path, sizeof(path), "%s/w18_lists_maps.beam", argv[1]);
    uint8_t *w18 = load_file(path, &w18_len);
    snprintf(path, sizeof(path), "%s/w19_sort.beam", argv[1]);
    uint8_t *w19 = load_file(path, &w19_len);
    snprintf(path, sizeof(path), "%s/w20_cmp_keysort.beam", argv[1]);
    uint8_t *w20 = load_file(path, &w20_len);
    snprintf(path, sizeof(path), "%s/w21_key_mon.beam", argv[1]);
    uint8_t *w21 = load_file(path, &w21_len);
    snprintf(path, sizeof(path), "%s/w22_vfs_actors.beam", argv[1]);
    uint8_t *w22 = load_file(path, &w22_len);
    snprintf(path, sizeof(path), "%s/w23_maps_keymerge.beam", argv[1]);
    uint8_t *w23 = load_file(path, &w23_len);

    if (!pp || !sr || !sv || !cp || !w2 || !gc || !ls || !lf || !ld || !w3 || !w4 || !wg || !wm || !wc || !w6m || !w7m || !w9m || !w10 || !w11 || !w12 || !w13 || !w14 || !w15 || !w16 || !w17 || !w18 || !w19 || !w20 || !w21 || !w22 || !w23) {
        fprintf(stderr, "error: failed to load .beam fixtures from %s\n", argv[1]);
        free(pp); free(sr); free(sv); free(cp); free(w2); free(gc);
        free(ls); free(lf); free(ld); free(w3); free(w4); free(wg); free(wm); free(wc); free(w6m); free(w7m); free(w9m); free(w10); free(w11); free(w12); free(w13); free(w14); free(w15); free(w16); free(w17); free(w18); free(w19); free(w20); free(w21); free(w22); free(w23);
        return 2;
    }

    (void)test_operand_decoder();
    (void)test_malformed_iff(pp, pp_len);
    (void)test_ping_pong(pp, pp_len);
    (void)test_selective_recv(sr, sr_len);
    (void)test_supervision(sv, sv_len);
    (void)test_caps(cp, cp_len);
    (void)test_w2_features(w2, w2_len);
    (void)test_gc_stress(gc, gc_len);
    (void)test_w3_zlib_litt(ls, ls_len, lf, lf_len, ld, ld_len);
    (void)test_w3_features(w3, w3_len);
    (void)test_w4_features(w4, w4_len);
    (void)test_w4_arena_grow(wg, wg_len);
    (void)test_w5_maps(wm, wm_len);
    (void)test_w5_caps(wc, wc_len);
    (void)test_w6_maps(w6m, w6m_len);
    (void)test_w7_maps_stdlib(w7m, w7m_len);
    (void)test_w9_maps_extra(w9m, w9m_len);
    (void)test_w10_maps_lists(w10, w10_len);
    (void)test_w11_lists_extra(w11, w11_len);
    (void)test_w12_lists_hof(w12, w12_len);
    (void)test_w13_lists_hof2(w13, w13_len);
    (void)test_w14_maps_hof(w14, w14_len);
    (void)test_w15_hof_extra(w15, w15_len);
    (void)test_w16_lists_more(w16, w16_len);
    (void)test_w17_lists_util(w17, w17_len);
    (void)test_w18_lists_maps(w18, w18_len);
    (void)test_term_cmp_direct();
    (void)test_w19_sort(w19, w19_len);
    (void)test_w20_cmp_keysort(w20, w20_len);
    (void)test_w21_key_mon(w21, w21_len);
    (void)test_w22_vfs_actors(w22, w22_len);
    (void)test_w23_maps_keymerge(w23, w23_len);

    free(pp);
    free(sr);
    free(sv);
    free(cp);
    free(w2);
    free(gc);
    free(ls);
    free(lf);
    free(ld);
    free(w3);
    free(w4);
    free(wg);
    free(wm);
    free(wc);
    free(w6m);
    free(w7m);
    free(w9m);
    free(w10);
    free(w11);
    free(w12);
    free(w13);
    free(w14);
    free(w15);
    free(w16);
    free(w17);
    free(w18);
    free(w19);
    free(w20);
    free(w21);
    free(w22);
    free(w23);

    if (g_failures != 0) {
        fprintf(stderr, "FAILED: %d check(s) failed\n", g_failures);
        return 1;
    }
    printf("ALL BEAM HOST TESTS PASSED\n");
    return 0;
}
