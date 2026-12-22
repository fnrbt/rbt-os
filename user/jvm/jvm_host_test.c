/* Host unit test runner for the rbt-os capability-scoped JVM.
 *
 * Exercises:
 *   - Objects, inheritance, constructors, field get/put, virtual dispatch, statics
 *   - Arrays (int[], byte[] sign extension), arraylength, bounds/null/negative-size checks
 *   - Recursion (fib, fact), loops (iinc/goto), branches, div/rem including INT_MIN/-1
 *   - Exceptions (athrow, try/catch, cross-frame unwinding, catch-all, uncaught)
 *   - Capability grants (rbt/cap/Clock, Random, Pkg) & revocations
 *   - Ambient authority denials (java/io/File.<init>, java/lang/Runtime.exec, java/net/Socket)
 *   - Step budget & GC slot reclamation
 *   - Malformed .class parser rejection (11 negative fixtures + oversized class)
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
    if (hash_hi == 0x0123456789ABCDEFULL && hash_lo == 0xFEDCBA9876543210ULL) {
        *out_size = 15ULL;
        return 77;
    }
    return -1;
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
        { "BadExcRange",  g_bad_BadExcRange,  sizeof(g_bad_BadExcRange) },
        { "BadMaxStack",  g_bad_BadMaxStack,  sizeof(g_bad_BadMaxStack) },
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
    /* Descriptor validation. */
    CHECK(jvm_parse_method_desc((const uint8_t *)"(II)I", 5U, NULL, NULL, NULL) == JVM_OK,
          "valid method descriptor accepted");
    CHECK(jvm_parse_method_desc((const uint8_t *)"(JJ)J", 5U, NULL, NULL, NULL) == JVM_OK,
          "valid long method descriptor accepted");
    CHECK(jvm_parse_method_desc((const uint8_t *)"(I", 2U, NULL, NULL, NULL) != JVM_OK,
          "malformed method descriptor rejected");
}

int main(void) {
    printf("=== rbt-os capability-scoped JVM host test suite ===\n");

    test_malformed_classes();

    size_t arena_cap = 262144U;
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
          cap_ctx.last_hash_hi == 0x0123456789ABCDEFULL &&
          cap_ctx.last_hash_lo == 0xFEDCBA9876543210ULL,
          "rbt/cap/Pkg.openAsset(long,long) matches content hash");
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

    free(arena_buf);
    printf("Results: %d passed, %d failed\n", g_pass, g_fail);
    return (g_fail == 0) ? 0 : 1;
}
