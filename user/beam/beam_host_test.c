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

/* ========================================================================= */
/* Deterministic mock capability provider                                    */
/* ========================================================================= */

typedef struct host_cap_ctx {
    int granted;
    uint64_t clock_ns;
    uint64_t expected_hi;
    uint64_t expected_lo;
    uint64_t asset_size;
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
    *out_handle = 7;
    *out_size = c->asset_size;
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

    /* 8. Compressed LitT rejected cleanly */
    const uint8_t comp_litt[] = {
        'F', 'O', 'R', '1', 0, 0, 0, 16, 'B', 'E', 'A', 'M',
        'L', 'i', 't', 'T', 0, 0, 0, 4, 0, 0, 0, 10
    };
    CHECK(beam_iff_parse(comp_litt, sizeof(comp_litt), &mod) == BEAM_ERR_UNSUPPORTED,
          "reject compressed LitT");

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
    beam_cap_ops_t cops = { &cctx, mock_clock_ns, mock_get_random, mock_pkg_open };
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
    beam_cap_ops_t cops = { &cctx, mock_clock_ns, mock_get_random, mock_pkg_open };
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
    beam_cap_ops_t cops = { &cctx, mock_clock_ns, mock_get_random, mock_pkg_open };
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
        .clock_ns = 12345ULL,
        .expected_hi = 0x0123456789ABCDEFULL,
        .expected_lo = 0x0FEDCBA987654321ULL,
        .asset_size = 15ULL
    };
    beam_alloc_ops_t aops = { &actx, host_alloc_pages, host_free_pages };
    beam_cap_ops_t cops = { &cctx, mock_clock_ns, mock_get_random, mock_pkg_open };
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
    CHECK(vm.stats.cap_pkg_calls == 1U, "pkg_open called once");
    CHECK(vm.stats.cap_denials == 3U, "3 ambient BIF calls denied");
    beam_vm_reset(&vm);
    CHECK(actx.allocs == actx.frees && actx.bytes_live == 0U, "zero leaked arenas");

    /* 2. Revoked/missing capabilities fail closed with cap_denied */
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

    printf("PASS: test_caps (clock=1, rand=1, pkg=1, ambient_denied=3, revoked_denied=1)\n");
    return 0;
}

int main(int argc, char **argv) {
    if (argc != 2) {
        fprintf(stderr, "usage: %s <beam-fixture-dir>\n", argv[0]);
        return 2;
    }

    char path[512];
    size_t pp_len = 0, sr_len = 0, sv_len = 0, cp_len = 0;

    snprintf(path, sizeof(path), "%s/ping_pong.beam", argv[1]);
    uint8_t *pp = load_file(path, &pp_len);
    snprintf(path, sizeof(path), "%s/selective_recv.beam", argv[1]);
    uint8_t *sr = load_file(path, &sr_len);
    snprintf(path, sizeof(path), "%s/supervision.beam", argv[1]);
    uint8_t *sv = load_file(path, &sv_len);
    snprintf(path, sizeof(path), "%s/caps.beam", argv[1]);
    uint8_t *cp = load_file(path, &cp_len);

    if (!pp || !sr || !sv || !cp) {
        fprintf(stderr, "error: failed to load .beam fixtures from %s\n", argv[1]);
        free(pp); free(sr); free(sv); free(cp);
        return 2;
    }

    (void)test_operand_decoder();
    (void)test_malformed_iff(pp, pp_len);
    (void)test_ping_pong(pp, pp_len);
    (void)test_selective_recv(sr, sr_len);
    (void)test_supervision(sv, sv_len);
    (void)test_caps(cp, cp_len);

    free(pp);
    free(sr);
    free(sv);
    free(cp);

    if (g_failures != 0) {
        fprintf(stderr, "FAILED: %d check(s) failed\n", g_failures);
        return 1;
    }
    printf("ALL BEAM HOST TESTS PASSED\n");
    return 0;
}
