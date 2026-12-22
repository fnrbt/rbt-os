/* Freestanding ring-3 capability-scoped JVM guest for rbt-os (UmSandbox).
 *
 * Uses only capability RBT_SYS_* syscalls (0x1001..0x101E) via ../dotnet-pal/rbt_pal.h:
 *   - RBT_SYS_SET_FS_BASE     (TLS initialization)
 *   - RBT_SYS_ALLOC_PAGES     (bounded RW arena heap, strictly no RWX)
 *   - RBT_SYS_FREE_PAGES      (arena release on exit)
 *   - RBT_SYS_CLOCK_NOW_NS    (rbt/cap/Clock.nowNs)
 *   - RBT_SYS_GET_RANDOM      (rbt/cap/Random.nextBytes)
 *   - RBT_SYS_PKG_OPEN_ASSET  (rbt/cap/Pkg.openAsset & classloader adapter)
 *   - RBT_SYS_PKG_READ_ASSET  (rbt/cap/Pkg.readAsset & classloader adapter)
 *   - RBT_SYS_PKG_CLOSE_ASSET (rbt/cap/Pkg.closeAsset & guaranteed handle close)
 *   - RBT_SYS_WRITE_LOG       (rbt/cap/Log.write)
 *   - RBT_SYS_VFS_*           (rbt/cap/Vfs open/read/write/stat/mkdir/list/rename/truncate/close/unlink/revoke)
 *   - RBT_SYS_EXIT            (sandbox termination)
 */
#include "../dotnet-pal/rbt_pal.h"
#include "jvm.h"
#include "jvm_fixtures.h"

/* Compile-time ABI lock between freestanding jvm.h and rbt_pal.h. */
_Static_assert(sizeof(jvm_vfs_stat_t) == sizeof(rbt_pal_vfs_stat_t), "vfs_stat size mismatch");
_Static_assert(sizeof(jvm_vfs_dirent_t) == sizeof(rbt_pal_vfs_dirent_t), "vfs_dirent size mismatch");
_Static_assert(offsetof(jvm_vfs_stat_t, size) == offsetof(rbt_pal_vfs_stat_t, size), "vfs_stat.size offset");
_Static_assert(offsetof(jvm_vfs_dirent_t, name) == offsetof(rbt_pal_vfs_dirent_t, name), "vfs_dirent.name offset");
_Static_assert(JVM_VFS_RIGHT_READ == RBT_VFS_RIGHT_READ, "VFS read right mismatch");
_Static_assert(JVM_VFS_RIGHT_WRITE == RBT_VFS_RIGHT_WRITE, "VFS write right mismatch");
_Static_assert(JVM_VFS_NAME_MAX == RBT_PAL_VFS_NAME_MAX, "VFS name max mismatch");
_Static_assert(JVM_PAL_EPERM == RBT_EPERM && JVM_PAL_ENOENT == RBT_ENOENT &&
               JVM_PAL_ENOMEM == RBT_ENOMEM && JVM_PAL_EACCES == RBT_EACCES &&
               JVM_PAL_EINVAL == RBT_EINVAL && JVM_PAL_ENOSYS == RBT_ENOSYS &&
               JVM_PAL_EREVOKED == RBT_EREVOKED, "PAL errno mismatch");

#define JVM_GUEST_ARENA_PAGES 64U /* 256 KiB bounded arena */
#define JVM_GUEST_PAGE_SIZE   4096U
#define JVM_GUEST_PKG_BUF_CAP 32768U /* 32 KiB bounded package-asset read buffer */
#define JVM_GUEST_PKG_CHUNK   4096U

/* Freestanding memory intrinsics in case GCC emits implicit calls under -O2. */
void *memcpy(void *dst, const void *src, size_t n) {
    return jvm_memcpy(dst, src, n);
}

void *memset(void *dst, int c, size_t n) {
    return jvm_memset(dst, c, n);
}

void *memmove(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    if (d < s) {
        for (size_t i = 0; i < n; i++) {
            d[i] = s[i];
        }
    } else if (d > s) {
        for (size_t i = n; i > 0U; i--) {
            d[i - 1U] = s[i - 1U];
        }
    }
    return dst;
}

int memcmp(const void *a, const void *b, size_t n) {
    return jvm_memcmp(a, b, n);
}

static rbt_pal_tls_t g_tls;
static jvm_vm_t g_vm;
static jvm_class_t g_c_base;
static jvm_class_t g_c_derived;
static jvm_class_t g_c_obj;
static jvm_class_t g_c_arr;
static jvm_class_t g_c_ctrl;
static jvm_class_t g_c_myex;
static jvm_class_t g_c_ex;
static jvm_class_t g_c_cap;
static jvm_class_t g_c_w2;
static jvm_class_t g_c_biface;
static jvm_class_t g_c_siface;
static jvm_class_t g_c_eiface;
static jvm_class_t g_c_impla;
static jvm_class_t g_c_implb;
static jvm_class_t g_c_implbc;
static jvm_class_t g_c_incomp;
static jvm_class_t g_c_absm;
static jvm_class_t g_c_unrel;
static jvm_class_t g_c_w3;
static jvm_class_t g_c_w4;
static jvm_class_t g_c_w5;
static jvm_class_t g_c_w6;
static jvm_class_t g_c_w7;
static jvm_class_t g_c_w8;
static jvm_class_t g_c_w10;
static jvm_class_t g_c_w11;
static jvm_class_t g_c_w12;
static jvm_class_t g_c_w13;
static jvm_class_t g_c_w14;
static jvm_class_t g_c_w15;
static jvm_class_t g_c_w16;
static jvm_class_t g_c_w17;
static jvm_class_t g_c_w18;
static jvm_class_t g_c_w19;
static jvm_class_t g_c_w20;
static jvm_class_t g_c_w21;
static jvm_class_t g_c_w22;
static jvm_class_t g_c_w23;
static jvm_class_t g_c_w24;
static jvm_class_t g_c_w25;
static jvm_class_t g_c_w26;
static jvm_class_t g_c_w27;
static jvm_class_t g_c_w28;
static jvm_class_t g_c_w29;
static jvm_class_t g_c_w30;
static jvm_class_t g_c_w31;
static jvm_class_t g_c_arraylist;
static jvm_class_t g_c_hashmap;
static jvm_class_t g_c_capentry;
static jvm_class_t g_c_capapp;
static jvm_class_t g_c_w33;
static jvm_class_t g_c_bad;
static uint8_t g_pkg_read_buf[JVM_GUEST_PKG_BUF_CAP];
static jvm_pkg_asset_adapter_t g_pkg_adapter;

static int pal_clock_cb(void *ctx, uint64_t *out_ns) {
    (void)ctx;
    return rbt_pal_clock_now_ns(out_ns);
}

static int pal_random_cb(void *ctx, uint8_t *buf, size_t len) {
    (void)ctx;
    return rbt_pal_get_random(buf, len);
}

static int pal_pkg_get_errno_cb(void *ctx) {
    (void)ctx;
    return *rbt_pal_errno();
}

static int64_t pal_pkg_open_cb(
    void *ctx,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    uint64_t *out_size)
{
    (void)ctx;
    return rbt_pal_pkg_open_asset(pkg_cap, hash_hi, hash_lo, out_size);
}

static int64_t pal_pkg_read_cb(
    void *ctx,
    int64_t asset_handle,
    uint64_t offset,
    void *dst,
    size_t len)
{
    (void)ctx;
    return rbt_pal_pkg_read_asset(asset_handle, offset, dst, len);
}

static int pal_pkg_close_cb(void *ctx, int64_t asset_handle) {
    (void)ctx;
    return rbt_pal_pkg_close_asset(asset_handle);
}

static int64_t pal_vfs_open_cb(
    void *ctx,
    uint64_t vfs_cap,
    const char *rel_path,
    size_t path_len,
    uint32_t open_rights)
{
    (void)ctx;
    return rbt_pal_vfs_open(vfs_cap, rel_path, path_len, open_rights);
}

static int64_t pal_vfs_read_cb(
    void *ctx,
    uint64_t vfs_cap,
    int64_t fd,
    uint64_t offset,
    void *dst,
    size_t len)
{
    (void)ctx;
    return rbt_pal_vfs_read(vfs_cap, fd, offset, dst, len);
}

static int64_t pal_vfs_write_cb(
    void *ctx,
    uint64_t vfs_cap,
    int64_t fd,
    uint64_t offset,
    const void *src,
    size_t len)
{
    (void)ctx;
    return rbt_pal_vfs_write(vfs_cap, fd, offset, src, len);
}

static int pal_vfs_stat_cb(
    void *ctx,
    uint64_t vfs_cap,
    const char *rel_path,
    size_t path_len,
    jvm_vfs_stat_t *out_stat)
{
    (void)ctx;
    return rbt_pal_vfs_stat(vfs_cap, rel_path, path_len, (rbt_pal_vfs_stat_t *)out_stat);
}

static int pal_vfs_mkdir_cb(
    void *ctx,
    uint64_t vfs_cap,
    const char *rel_path,
    size_t path_len)
{
    (void)ctx;
    return rbt_pal_vfs_mkdir(vfs_cap, rel_path, path_len);
}

static int64_t pal_vfs_list_cb(
    void *ctx,
    uint64_t vfs_cap,
    const char *rel_path,
    size_t path_len,
    jvm_vfs_dirent_t *out_entries,
    size_t max_entries,
    uint64_t *out_total)
{
    (void)ctx;
    return rbt_pal_vfs_list(
        vfs_cap,
        rel_path,
        path_len,
        (rbt_pal_vfs_dirent_t *)out_entries,
        max_entries,
        out_total);
}

static int pal_vfs_rename_cb(
    void *ctx,
    uint64_t vfs_cap,
    const char *old_rel_path,
    size_t old_path_len,
    const char *new_rel_path,
    size_t new_path_len)
{
    (void)ctx;
    return rbt_pal_vfs_rename(vfs_cap, old_rel_path, old_path_len, new_rel_path, new_path_len);
}

static int pal_vfs_truncate_cb(
    void *ctx,
    uint64_t vfs_cap,
    int64_t fd,
    uint64_t new_size)
{
    (void)ctx;
    return rbt_pal_vfs_truncate(vfs_cap, fd, new_size);
}

static int64_t pal_write_log_cb(void *ctx, uint64_t log_cap, const void *buf, size_t len) {
    (void)ctx;
    return rbt_pal_write_log(log_cap, buf, len);
}

static int pal_vfs_close_cb(void *ctx, uint64_t vfs_cap, int64_t fd) {
    (void)ctx;
    return rbt_pal_vfs_close(vfs_cap, fd);
}

static int pal_vfs_unlink_cb(void *ctx, uint64_t vfs_cap, const char *rel_path, size_t path_len) {
    (void)ctx;
    return rbt_pal_vfs_unlink(vfs_cap, rel_path, path_len);
}

static int pal_vfs_revoke_cb(void *ctx, uint64_t vfs_cap) {
    (void)ctx;
    return rbt_pal_vfs_revoke(vfs_cap);
}

static int pal_err_to_jvm_status(int pal_err) {
    switch (pal_err) {
    case RBT_EPERM:
    case RBT_EACCES:
    case RBT_EREVOKED:
        return JVM_ERR_ACCESS_DENIED;
    case RBT_ENOSYS:
        return JVM_ERR_UNSUPPORTED_OP;
    case RBT_ENOMEM:
        return JVM_ERR_OOM;
    case RBT_EINVAL:
        return JVM_ERR_INVALID_ARG;
    case RBT_ENOENT:
    default:
        return JVM_ERR_NOT_FOUND;
    }
}

static int pal_pkg_read_class_cb(
    void *ctx,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    const uint8_t **out_bytes,
    size_t *out_len)
{
    jvm_pkg_asset_adapter_t *ad = (jvm_pkg_asset_adapter_t *)ctx;
    int rc = jvm_pkg_read_via_asset_api(ad, pkg_cap, hash_hi, hash_lo, out_bytes, out_len);
    if (rc == JVM_ERR_NOT_FOUND && ad != NULL && ad->last_err != 0) {
        return pal_err_to_jvm_status(ad->last_err);
    }
    return rc;
}

static int load_cls(jvm_class_t *slot, const uint8_t *data, size_t len) {
    if (jvm_class_parse(&g_vm.arena, data, len, slot) != JVM_OK) {
        return -1;
    }
    if (jvm_vm_add_class(&g_vm, slot) != JVM_OK) {
        return -1;
    }
    return 0;
}

static int str_eq(const char *a, const char *b) {
    size_t la = jvm_strlen(a);
    size_t lb = jvm_strlen(b);
    return la == lb && jvm_memcmp(a, b, la) == 0;
}

void __attribute__((used)) jvm_guest_main(uint64_t pkg_cap) {
    if (rbt_pal_init_tls(&g_tls) != RBT_OK) {
        rbt_pal_exit(1);
    }

    size_t arena_bytes = (size_t)JVM_GUEST_ARENA_PAGES * JVM_GUEST_PAGE_SIZE;
    void *arena_mem = rbt_pal_alloc_pages(0, JVM_GUEST_ARENA_PAGES, RBT_PROT_READWRITE);
    if (arena_mem == NULL) {
        rbt_pal_exit(2);
    }

    /* Negative parser check before VM execution. */
    jvm_arena_t tmp_arena;
    jvm_arena_init(&tmp_arena, arena_mem, 16384U);
    if (jvm_class_parse(&tmp_arena, g_bad_BadMagic, sizeof(g_bad_BadMagic), &g_c_bad) != JVM_ERR_MAGIC ||
        jvm_class_parse(&tmp_arena, g_bad_LongOverflow, sizeof(g_bad_LongOverflow), &g_c_bad) != JVM_ERR_BAD_CP_INDEX) {
        (void)rbt_pal_free_pages(arena_mem, JVM_GUEST_ARENA_PAGES);
        rbt_pal_exit(3);
    }

    jvm_memset(&g_pkg_adapter, 0, sizeof(g_pkg_adapter));
    g_pkg_adapter.buf = g_pkg_read_buf;
    g_pkg_adapter.buf_cap = sizeof(g_pkg_read_buf);
    g_pkg_adapter.chunk_size = JVM_GUEST_PKG_CHUNK;
    g_pkg_adapter.get_errno = pal_pkg_get_errno_cb;
    g_pkg_adapter.open_asset = pal_pkg_open_cb;
    g_pkg_adapter.read_asset = pal_pkg_read_cb;
    g_pkg_adapter.close_asset = pal_pkg_close_cb;

    jvm_caps_t caps;
    jvm_memset(&caps, 0, sizeof(caps));
    caps.ctx = &g_pkg_adapter;
    caps.pkg_cap = pkg_cap;
    caps.log_cap = (pkg_cap != 0ULL) ? RBT_PAL_LOG_CAP_DEFAULT : 0ULL;
    caps.vfs_cap = (pkg_cap != 0ULL) ? RBT_PAL_VFS_CAP_DEFAULT : 0ULL;
    caps.allow_clock = 1U;
    caps.allow_random = 1U;
    caps.allow_pkg = (pkg_cap != 0ULL) ? 1U : 0U;
    caps.allow_log = (caps.log_cap != 0ULL) ? 1U : 0U;
    caps.allow_vfs = (caps.vfs_cap != 0ULL) ? 1U : 0U;
    caps.clock_now_ns = pal_clock_cb;
    caps.get_random = pal_random_cb;
    caps.pkg_open_asset = pal_pkg_open_cb;
    caps.pkg_read_asset = pal_pkg_read_cb;
    caps.pkg_close_asset = pal_pkg_close_cb;
    caps.pkg_read_class = pal_pkg_read_class_cb;
    caps.write_log = pal_write_log_cb;
    caps.vfs_last_err = pal_pkg_get_errno_cb;
    caps.vfs_open = pal_vfs_open_cb;
    caps.vfs_read = pal_vfs_read_cb;
    caps.vfs_write = pal_vfs_write_cb;
    caps.vfs_stat = pal_vfs_stat_cb;
    caps.vfs_mkdir = pal_vfs_mkdir_cb;
    caps.vfs_list = pal_vfs_list_cb;
    caps.vfs_rename = pal_vfs_rename_cb;
    caps.vfs_truncate = pal_vfs_truncate_cb;
    caps.vfs_close = pal_vfs_close_cb;
    caps.vfs_unlink = pal_vfs_unlink_cb;
    caps.vfs_revoke = pal_vfs_revoke_cb;

    if (jvm_vm_init(&g_vm, arena_mem, arena_bytes, &caps) != JVM_OK) {
        (void)rbt_pal_free_pages(arena_mem, JVM_GUEST_ARENA_PAGES);
        rbt_pal_exit(4);
    }

    /* Load 51 classes into g_vm (JVM_MAX_CLASSES = 96, 45 slots headroom). */
    if (load_cls(&g_c_base, g_class_Base, sizeof(g_class_Base)) != 0 ||
        load_cls(&g_c_derived, g_class_Derived, sizeof(g_class_Derived)) != 0 ||
        load_cls(&g_c_obj, g_class_ObjectTest, sizeof(g_class_ObjectTest)) != 0 ||
        load_cls(&g_c_arr, g_class_ArrayTest, sizeof(g_class_ArrayTest)) != 0 ||
        load_cls(&g_c_ctrl, g_class_ControlTest, sizeof(g_class_ControlTest)) != 0 ||
        load_cls(&g_c_myex, g_class_MyAppException, sizeof(g_class_MyAppException)) != 0 ||
        load_cls(&g_c_ex, g_class_ExceptionTest, sizeof(g_class_ExceptionTest)) != 0 ||
        load_cls(&g_c_cap, g_class_CapTest, sizeof(g_class_CapTest)) != 0 ||
        load_cls(&g_c_w2, g_class_Wave2Test, sizeof(g_class_Wave2Test)) != 0 ||
        load_cls(&g_c_biface, g_class_BaseIface, sizeof(g_class_BaseIface)) != 0 ||
        load_cls(&g_c_siface, g_class_SubIface, sizeof(g_class_SubIface)) != 0 ||
        load_cls(&g_c_eiface, g_class_ExtraIface, sizeof(g_class_ExtraIface)) != 0 ||
        load_cls(&g_c_impla, g_class_ImplA, sizeof(g_class_ImplA)) != 0 ||
        load_cls(&g_c_implb, g_class_ImplB, sizeof(g_class_ImplB)) != 0 ||
        load_cls(&g_c_implbc, g_class_ImplBChild, sizeof(g_class_ImplBChild)) != 0 ||
        load_cls(&g_c_incomp, g_class_IncompleteImpl, sizeof(g_class_IncompleteImpl)) != 0 ||
        load_cls(&g_c_absm, g_class_AbstractMethodImpl, sizeof(g_class_AbstractMethodImpl)) != 0 ||
        load_cls(&g_c_unrel, g_class_UnrelatedClass, sizeof(g_class_UnrelatedClass)) != 0 ||
        load_cls(&g_c_w3, g_class_Wave3Test, sizeof(g_class_Wave3Test)) != 0 ||
        load_cls(&g_c_w4, g_class_Wave4Test, sizeof(g_class_Wave4Test)) != 0 ||
        load_cls(&g_c_w5, g_class_Wave5Test, sizeof(g_class_Wave5Test)) != 0 ||
        load_cls(&g_c_w6, g_class_Wave6Test, sizeof(g_class_Wave6Test)) != 0 ||
        load_cls(&g_c_w7, g_class_Wave7Test, sizeof(g_class_Wave7Test)) != 0 ||
        load_cls(&g_c_w8, g_class_Wave8Test, sizeof(g_class_Wave8Test)) != 0 ||
        load_cls(&g_c_w10, g_class_Wave10Test, sizeof(g_class_Wave10Test)) != 0 ||
        load_cls(&g_c_w11, g_class_Wave11Test, sizeof(g_class_Wave11Test)) != 0 ||
        load_cls(&g_c_w12, g_class_Wave12Test, sizeof(g_class_Wave12Test)) != 0 ||
        load_cls(&g_c_w13, g_class_Wave13Test, sizeof(g_class_Wave13Test)) != 0 ||
        load_cls(&g_c_w14, g_class_Wave14Test, sizeof(g_class_Wave14Test)) != 0 ||
        load_cls(&g_c_w15, g_class_Wave15Test, sizeof(g_class_Wave15Test)) != 0 ||
        load_cls(&g_c_w16, g_class_Wave16Test, sizeof(g_class_Wave16Test)) != 0 ||
        load_cls(&g_c_w17, g_class_Wave17Test, sizeof(g_class_Wave17Test)) != 0 ||
        load_cls(&g_c_w18, g_class_Wave18Test, sizeof(g_class_Wave18Test)) != 0 ||
        load_cls(&g_c_w19, g_class_Wave19Test, sizeof(g_class_Wave19Test)) != 0 ||
        load_cls(&g_c_w20, g_class_Wave20Test, sizeof(g_class_Wave20Test)) != 0 ||
        load_cls(&g_c_w21, g_class_Wave21Test, sizeof(g_class_Wave21Test)) != 0 ||
        load_cls(&g_c_w22, g_class_Wave22Test, sizeof(g_class_Wave22Test)) != 0 ||
        load_cls(&g_c_w23, g_class_Wave23Test, sizeof(g_class_Wave23Test)) != 0 ||
        load_cls(&g_c_w24, g_class_Wave24Test, sizeof(g_class_Wave24Test)) != 0 ||
        load_cls(&g_c_w25, g_class_Wave25Test, sizeof(g_class_Wave25Test)) != 0 ||
        load_cls(&g_c_w26, g_class_Wave26Test, sizeof(g_class_Wave26Test)) != 0 ||
        load_cls(&g_c_w27, g_class_Wave27Test, sizeof(g_class_Wave27Test)) != 0 ||
        load_cls(&g_c_w28, g_class_Wave28Test, sizeof(g_class_Wave28Test)) != 0 ||
        load_cls(&g_c_w29, g_class_Wave29Test, sizeof(g_class_Wave29Test)) != 0 ||
        load_cls(&g_c_w30, g_class_Wave30Test, sizeof(g_class_Wave30Test)) != 0 ||
        load_cls(&g_c_w31, g_class_Wave31Test, sizeof(g_class_Wave31Test)) != 0 ||
        load_cls(&g_c_arraylist, g_class_ArrayList, sizeof(g_class_ArrayList)) != 0 ||
        load_cls(&g_c_hashmap, g_class_HashMap, sizeof(g_class_HashMap)) != 0 ||
        load_cls(&g_c_capentry, g_class_CapReportEntry, sizeof(g_class_CapReportEntry)) != 0 ||
        load_cls(&g_c_capapp, g_class_CapReportApp, sizeof(g_class_CapReportApp)) != 0 ||
        load_cls(&g_c_w33, g_class_Wave33Test, sizeof(g_class_Wave33Test)) != 0) {
        (void)rbt_pal_free_pages(arena_mem, JVM_GUEST_ARENA_PAGES);
        rbt_pal_exit(5);
    }

    jvm_val_t ret;
    jvm_val_t arg;
    int exit_code = 0;

    if (jvm_vm_invoke_static(&g_vm, "ObjectTest", "run", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 93) {
        exit_code = 10;
        goto done;
    }

    if (jvm_vm_invoke_static(&g_vm, "ArrayTest", "sumSquares", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 80) {
        exit_code = 11;
        goto done;
    }

    arg.kind = JVM_VAL_INT;
    arg.v.i = 5;
    if (jvm_vm_invoke_static(&g_vm, "ArrayTest", "oobCaught", "(I)I", &arg, 1, &ret) != JVM_OK ||
        ret.v.i != 100) {
        exit_code = 12;
        goto done;
    }

    arg.v.i = 10;
    if (jvm_vm_invoke_static(&g_vm, "ControlTest", "fib", "(I)I", &arg, 1, &ret) != JVM_OK ||
        ret.v.i != 55) {
        exit_code = 13;
        goto done;
    }

    arg.v.i = 123;
    if (jvm_vm_invoke_static(&g_vm, "ExceptionTest", "outerCatch", "(I)I", &arg, 1, &ret) != JVM_OK ||
        ret.v.i != 123) {
        exit_code = 14;
        goto done;
    }

    if (jvm_vm_invoke_static(&g_vm, "CapTest", "deniedFileInit", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "CapTest", "deniedRuntimeExec", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "CapTest", "deniedSocket", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 15;
        goto done;
    }

    if (jvm_vm_invoke_static(&g_vm, "CapTest", "deniedFileUncaught", "()V", NULL, 0, NULL) != JVM_ERR_UNCAUGHT_EX ||
        !str_eq(g_vm.last_exception, "java/lang/SecurityException")) {
        exit_code = 16;
        goto done;
    }

    /* Exercise live capability syscalls via rbt.cap.* bytecode natives. */
    if (jvm_vm_invoke_static(&g_vm, "CapTest", "callClock", "()J", NULL, 0, &ret) != JVM_OK ||
        ret.kind != JVM_VAL_LONG) {
        exit_code = 17;
        goto done;
    }
    if (jvm_vm_invoke_static(&g_vm, "CapTest", "callRandom", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.kind != JVM_VAL_INT) {
        exit_code = 18;
        goto done;
    }
    if (pkg_cap != 0ULL) {
        /* Open real kernel Packages/1 store "pal-test" asset "hello.txt" ("from-packages-1", 15 bytes). */
        *rbt_pal_errno() = RBT_OK;
        if (jvm_vm_invoke_static(&g_vm, "CapTest", "callPkgOpen", "()J", NULL, 0, &ret) != JVM_OK ||
            ret.kind != JVM_VAL_LONG || ret.v.l <= 0L) {
            exit_code = 19;
            goto done;
        }
        int64_t asset_handle = ret.v.l;
        if (jvm_vm_invoke_static(&g_vm, "CapTest", "callPkgSize", "()J", NULL, 0, &ret) != JVM_OK ||
            ret.kind != JVM_VAL_LONG || ret.v.l != 15L) {
            (void)rbt_pal_pkg_close_asset(asset_handle);
            exit_code = 19;
            goto done;
        }
        static const char k_expected_hello[] = "from-packages-1";
        uint8_t hello_buf[sizeof(k_expected_hello) - 1U];
        int64_t nread = rbt_pal_pkg_read_asset(asset_handle, 0U, hello_buf, sizeof(hello_buf));
        int close_rc = rbt_pal_pkg_close_asset(asset_handle);
        if (nread != (int64_t)sizeof(hello_buf) ||
            jvm_memcmp(hello_buf, k_expected_hello, sizeof(hello_buf)) != 0 ||
            close_rc != RBT_OK) {
            exit_code = 19;
            goto done;
        }
        /* Wrong capability must fail at both kernel boundary (RBT_EPERM) and JVM boundary (SecurityException). */
        uint64_t bad_cap = (pkg_cap + 1ULL != 0ULL) ? (pkg_cap + 1ULL) : 1ULL;
        uint64_t bad_sz = 0ULL;
        *rbt_pal_errno() = RBT_OK;
        if (rbt_pal_pkg_open_asset(bad_cap,
                                   0xF694CE8DD5ED3057ULL, 0x69B458AD8C5C2657ULL,
                                   &bad_sz) != -1L ||
            *rbt_pal_errno() != RBT_EPERM) {
            exit_code = 26;
            goto done;
        }
        size_t saved_used = g_vm.arena.used;
        if (jvm_load_class_from_cap(&g_vm, bad_cap,
                                    0xDEADBEEFCAFEBABEULL, 0x0102030405060708ULL,
                                    NULL, NULL, NULL) != JVM_ERR_ACCESS_DENIED ||
            !str_eq(g_vm.last_exception, "java/lang/SecurityException") ||
            g_vm.arena.used != saved_used) {
            exit_code = 26;
            goto done;
        }
        /* Live adapter probe for missing asset: must reject with ENOENT without leaking arena. */
        *rbt_pal_errno() = RBT_OK;
        jvm_status_t lrc = jvm_load_class_from_cap(&g_vm, pkg_cap,
                                                   0xDEADBEEFCAFEBABEULL, 0x0102030405060708ULL,
                                                   NULL, NULL, NULL);
        if (lrc != JVM_ERR_NOT_FOUND || g_vm.arena.used != saved_used) {
            exit_code = 27;
            goto done;
        }
    } else {
        size_t saved_used = g_vm.arena.used;
        if (jvm_load_class_from_cap(&g_vm, 0ULL,
                                    0xDEADBEEFCAFEBABEULL, 0x0102030405060708ULL,
                                    NULL, NULL, NULL) != JVM_ERR_ACCESS_DENIED ||
            !str_eq(g_vm.last_exception, "java/lang/SecurityException") ||
            g_vm.arena.used != saved_used) {
            exit_code = 26;
            goto done;
        }
    }

    /* Wave 2 opcodes & GC reclamation smoke checks. */
    if (jvm_vm_invoke_static(&g_vm, "Wave2Test", "refArrayBasics", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 44 ||
        jvm_vm_invoke_static(&g_vm, "Wave2Test", "refArrayStoreCheck", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 31 ||
        jvm_vm_invoke_static(&g_vm, "Wave2Test", "castAndInstanceof", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave2Test", "swapDup2Test", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 107) {
        exit_code = 20;
        goto done;
    }
    arg.kind = JVM_VAL_INT;
    arg.v.i = -2;
    if (jvm_vm_invoke_static(&g_vm, "Wave2Test", "tableSwitchTest", "(I)I", &arg, 1, &ret) != JVM_OK ||
        ret.v.i != 200) {
        exit_code = 21;
        goto done;
    }
    arg.v.i = (-2147483647 - 1);
    if (jvm_vm_invoke_static(&g_vm, "Wave2Test", "lookupSwitchTest", "(I)I", &arg, 1, &ret) != JVM_OK ||
        ret.v.i != 999) {
        exit_code = 22;
        goto done;
    }

    /* Wave 3 interfaces, bitwise/shifts, ldc class literals, String helpers. */
    if (jvm_vm_invoke_static(&g_vm, "Wave3Test", "interfaceDispatch", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1291 ||
        jvm_vm_invoke_static(&g_vm, "Wave3Test", "interfaceCastAndInstanceof", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave3Test", "interfaceAbstractMissingCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave3Test", "interfaceNotImplCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave3Test", "bitwiseAndConvTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave3Test", "ldcClassLiteralTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave3Test", "stringHelpersTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 23;
        goto done;
    }

    /* Wave 4 long arith/shifts, narrowing, acmp, wide, String.substring, StringBuilder. */
    if (jvm_vm_invoke_static(&g_vm, "Wave4Test", "longArithTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave4Test", "narrowingTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave4Test", "acmpTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave4Test", "wideOpsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave4Test", "stringSubstringTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave4Test", "stringBuilderTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave4Test", "stringBuilderOverflowCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 24;
        goto done;
    }

    /* Wave 5 dup_x1, dup_x2, strict pop2/lcmp, multianewarray, String/StringBuilder. */
    if (jvm_vm_invoke_static(&g_vm, "Wave5Test", "dupX1Test", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave5Test", "dupX2Test", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave5Test", "pop2AndLcmpTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave5Test", "multiNewArrayTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave5Test", "multiNewArrayErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 31 ||
        jvm_vm_invoke_static(&g_vm, "Wave5Test", "stringOpsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave5Test", "stringOpsNullCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 7 ||
        jvm_vm_invoke_static(&g_vm, "Wave5Test", "stringBuilderW5Test", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 25;
        goto done;
    }

    /* Wave 6 java/util/Arrays.copyOf/fill and char[]/short[]/long[] primitive arrays. */
    if (jvm_vm_invoke_static(&g_vm, "Wave6Test", "arraysCopyOfIntTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave6Test", "arraysCopyOfByteTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave6Test", "arraysCopyOfObjectTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave6Test", "arraysFillTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave6Test", "arraysErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 255 ||
        jvm_vm_invoke_static(&g_vm, "Wave6Test", "primArraysCharShortLongTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave6Test", "primArrayErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 511) {
        exit_code = 28;
        goto done;
    }

    /* Wave 7 Arrays.copyOf([C/[S/[J), Arrays.equals([I/[B), String.compareTo/trim, Integer.parseInt. */
    if (jvm_vm_invoke_static(&g_vm, "Wave7Test", "arraysCopyOfExtraTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave7Test", "arraysEqualsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave7Test", "arraysExtraErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 63 ||
        jvm_vm_invoke_static(&g_vm, "Wave7Test", "stringCompareToTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave7Test", "stringTrimTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave7Test", "stringErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 3 ||
        jvm_vm_invoke_static(&g_vm, "Wave7Test", "integerParseIntTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave7Test", "integerParseIntErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 65535) {
        exit_code = 29;
        goto done;
    }

    /* Wave 8 Arrays.equals/fill([C/[S/[J), Long.parseLong, String.replace/toUpperCase/toLowerCase. */
    if (jvm_vm_invoke_static(&g_vm, "Wave8Test", "arraysEqualsExtraTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave8Test", "arraysFillExtraTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave8Test", "arraysFillExtraErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 7 ||
        jvm_vm_invoke_static(&g_vm, "Wave8Test", "longParseLongTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave8Test", "longParseLongErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 65535 ||
        jvm_vm_invoke_static(&g_vm, "Wave8Test", "stringReplaceTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave8Test", "stringCaseTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave8Test", "stringW8ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 7) {
        exit_code = 30;
        goto done;
    }

    /* Wave 10 Arrays.equals/fill([Z), StringBuilder.delete/setLength, multianewarray [[C/[[S/[[J. */
    if (jvm_vm_invoke_static(&g_vm, "Wave10Test", "arraysBoolTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave10Test", "arraysBoolErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave10Test", "stringBuilderDeleteTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave10Test", "stringBuilderSetLengthTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave10Test", "stringBuilderW10ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 127 ||
        jvm_vm_invoke_static(&g_vm, "Wave10Test", "multiNewArrayExtraPrimTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 31;
        goto done;
    }

    /* Wave 11 Arrays.copyOf([Z), OP_BASTORE & 1 masking, String.substring(I), StringBuilder.reverse/insert. */
    if (jvm_vm_invoke_static(&g_vm, "Wave11Test", "arraysCopyOfBoolTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave11Test", "boolBastoreMaskTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave11Test", "stringSubstring1ArgTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave11Test", "stringBuilderReverseTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave11Test", "stringBuilderInsertTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave11Test", "wave11ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1023) {
        exit_code = 32;
        goto done;
    }

    /* Wave 12 StringBuilder.insert(I/J/C), String.isEmpty/concat/lastIndexOf, Arrays.copyOfRange([I/[B). */
    if (jvm_vm_invoke_static(&g_vm, "Wave12Test", "sbInsertIntTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave12Test", "sbInsertLongTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave12Test", "sbInsertCharTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave12Test", "stringIsEmptyConcatTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave12Test", "stringLastIndexOfTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave12Test", "arraysCopyOfRangeTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave12Test", "wave12ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1048575) {
        exit_code = 33;
        goto done;
    }

    /* Wave 13 Arrays.copyOfRange([C/[S/[J/[Z/[Object;), String.indexOf(II)/lastIndexOf(String), StringBuilder.charAt(I). */
    if (jvm_vm_invoke_static(&g_vm, "Wave13Test", "copyOfRangeCharShortLongTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave13Test", "copyOfRangeBoolRefTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave13Test", "stringIndexOfFromTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave13Test", "stringLastIndexOfStrTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave13Test", "sbCharAtTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave13Test", "wave13ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 8388607) {
        exit_code = 34;
        goto done;
    }

    /* Wave 14 String.lastIndexOf(II)/indexOf(String,I), StringBuilder.setCharAt(IC)/substring(II), Arrays copyOf/copyOfRange refactor. */
    if (jvm_vm_invoke_static(&g_vm, "Wave14Test", "stringLastIndexOfFromTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave14Test", "stringIndexOfStrFromTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave14Test", "sbSetCharAtTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave14Test", "sbSubstringTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave14Test", "wave14ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 16383) {
        exit_code = 35;
        goto done;
    }

    /* Wave 15 String.lastIndexOf(String,I)/contains(CharSequence), StringBuilder.insert(IZ)/substring(I). */
    if (jvm_vm_invoke_static(&g_vm, "Wave15Test", "stringLastIndexOfStrFromTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave15Test", "stringContainsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave15Test", "sbInsertBoolTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave15Test", "sbSubstring1Test", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave15Test", "wave15ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 8191) {
        exit_code = 36;
        goto done;
    }

    /* Wave 16 StringBuilder.append(Z), String.valueOf(Z/C), String.equalsIgnoreCase(String). */
    if (jvm_vm_invoke_static(&g_vm, "Wave16Test", "sbAppendBoolTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave16Test", "stringValueOfBoolTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave16Test", "stringEqualsIgnoreCaseTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave16Test", "stringValueOfCharTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave16Test", "wave16ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 3) {
        exit_code = 37;
        goto done;
    }

    /* Wave 17 StringBuilder.append(CharSequence), String.startsWith(String,I), String.regionMatches(I,String,I,I). */
    if (jvm_vm_invoke_static(&g_vm, "Wave17Test", "sbAppendCharSeqTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave17Test", "stringStartsWithOffsetTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave17Test", "stringRegionMatchesTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave17Test", "wave17ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 31) {
        exit_code = 38;
        goto done;
    }

    /* Wave 18 String.regionMatches(Z,I,String,I,I) & StringBuilder.append(CharSequence,I,I). */
    if (jvm_vm_invoke_static(&g_vm, "Wave18Test", "stringRegionMatchesIgnoreCaseTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave18Test", "sbAppendCharSeqRangeTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave18Test", "wave18ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1023) {
        exit_code = 39;
        goto done;
    }

    /* Wave 19 StringBuilder.replace, StringBuilder.insert(CharSequence,I,I), String.contentEquals. */
    if (jvm_vm_invoke_static(&g_vm, "Wave19Test", "sbReplaceTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave19Test", "sbInsertCharSeqRangeTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave19Test", "stringContentEqualsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave19Test", "wave19ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 4095) {
        exit_code = 40;
        goto done;
    }

    /* Wave 20 StringBuilder.<init>(String), <init>(I), capacity(), ensureCapacity(I). */
    if (jvm_vm_invoke_static(&g_vm, "Wave20Test", "sbInitStringTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave20Test", "sbInitCapTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave20Test", "sbCapacityEnsureTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave20Test", "wave20ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 255) {
        exit_code = 41;
        goto done;
    }

    /* Wave 21 StringBuilder.<init>(CharSequence), trimToSize(), String.valueOf([C/[CII), toCharArray(). */
    if (jvm_vm_invoke_static(&g_vm, "Wave21Test", "sbInitCharSeqTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave21Test", "sbTrimToSizeTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave21Test", "stringCharArrayTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave21Test", "wave21ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 2047) {
        exit_code = 42;
        goto done;
    }

    /* Wave 22 java/lang/Character classification, case conversion, and radix digit helpers. */
    if (jvm_vm_invoke_static(&g_vm, "Wave22Test", "charClassTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave22Test", "charCaseTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave22Test", "charDigitTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave22Test", "charRoundTripTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 43;
        goto done;
    }

    /* Wave 23 StringBuilder.append([C), append([CII), insert(I[C), String.getChars(II[CI)V. */
    if (jvm_vm_invoke_static(&g_vm, "Wave23Test", "sbAppendCharsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave23Test", "sbAppendCharsRangeTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave23Test", "sbInsertCharsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave23Test", "stringGetCharsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave23Test", "wave23ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1048575) {
        exit_code = 44;
        goto done;
    }

    /* Wave 24 java/lang/Math int/long helpers & Integer/Long bit utilities. */
    if (jvm_vm_invoke_static(&g_vm, "Wave24Test", "mathIntLongTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave24Test", "intBitOpsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave24Test", "longBitOpsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 45;
        goto done;
    }

    /* Wave 25 String.replace(CharSequence,CharSequence) & Arrays.sort/binarySearch([I). */
    if (jvm_vm_invoke_static(&g_vm, "Wave25Test", "stringReplaceCsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave25Test", "arraysSortSearchTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave25Test", "wave25ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 4095) {
        exit_code = 46;
        goto done;
    }

    /* Wave 26 Arrays.sort/binarySearch([J/[C/[B/[S) & String.compareToIgnoreCase. */
    if (jvm_vm_invoke_static(&g_vm, "Wave26Test", "arraysSortSearchLongTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave26Test", "arraysSortSearchCharTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave26Test", "arraysSortSearchByteTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave26Test", "arraysSortSearchShortTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave26Test", "stringCompareToIgnoreCaseTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave26Test", "wave26ErrorsCaught", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 16383) {
        exit_code = 47;
        goto done;
    }

    /* Wave 27 Integer/Long radix formatting & Arrays.equals primitive overloads. */
    if (jvm_vm_invoke_static(&g_vm, "Wave27Test", "intRadixFormatTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave27Test", "longRadixFormatTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave27Test", "arraysEqualsAllPrimsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 48;
        goto done;
    }

    /* Wave 28 Integer/Long decimal & unsigned formatting and radix parsing. */
    if (jvm_vm_invoke_static(&g_vm, "Wave28Test", "intFormatTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave28Test", "intParseRadixTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave28Test", "longFormatTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave28Test", "longParseRadixTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 49;
        goto done;
    }

    /* Wave 29 Integer/Long unsigned parsing, comparison, division, and remainder. */
    if (jvm_vm_invoke_static(&g_vm, "Wave29Test", "intUnsignedParseTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave29Test", "intUnsignedOpsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave29Test", "longUnsignedParseTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave29Test", "longUnsignedOpsTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 50;
        goto done;
    }

    /* Wave 30 boxed primitives: Integer, Long, Boolean, Byte, Short, Character, Number. */
    if (jvm_vm_invoke_static(&g_vm, "Wave30Test", "integerBoxingTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave30Test", "longBoxingTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave30Test", "smallBoxingTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 51;
        goto done;
    }

    /* Wave 31 Boolean/Byte/Short/Character static helpers & boxed Comparable.compareTo. */
    if (jvm_vm_invoke_static(&g_vm, "Wave31Test", "smallStaticHelpersTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1 ||
        jvm_vm_invoke_static(&g_vm, "Wave31Test", "comparableCompareToTest", "()I", NULL, 0, &ret) != JVM_OK ||
        ret.v.i != 1) {
        exit_code = 52;
        goto done;
    }

    /* Wave 32 capability-scoped rbt/cap/Vfs + multi-class CapReportApp. */
    if (pkg_cap != 0ULL) {
        if (jvm_vm_invoke_static(&g_vm, "CapReportApp", "run", "()I", NULL, 0, &ret) != JVM_OK ||
            ret.v.i != 1 ||
            jvm_vm_invoke_static(&g_vm, "CapReportApp", "vfsErrorsTest", "()I", NULL, 0, &ret) != JVM_OK ||
            ret.v.i != 4095) {
            exit_code = 53;
            goto done;
        }
    } else {
        if (jvm_vm_invoke_static(&g_vm, "CapReportApp", "capDeniedTest", "()I", NULL, 0, &ret) != JVM_OK ||
            ret.v.i != 511) {
            exit_code = 53;
            goto done;
        }
    }

    /* Wave 33 capability-scoped rbt/cap/Log + rbt/cap/Vfs.{unlink,revoke}. */
    if (pkg_cap != 0ULL) {
        if (jvm_vm_invoke_static(&g_vm, "Wave33Test", "logAndUnlinkSmoke", "()I", NULL, 0, &ret) != JVM_OK ||
            ret.v.i != 1) {
            exit_code = 54;
            goto done;
        }
    } else {
        if (jvm_vm_invoke_static(&g_vm, "Wave33Test", "capDeniedTest", "()I", NULL, 0, &ret) != JVM_OK ||
            ret.v.i != 15) {
            exit_code = 54;
            goto done;
        }
    }

    (void)jvm_vm_gc(&g_vm);

done:
    (void)rbt_pal_free_pages(arena_mem, JVM_GUEST_ARENA_PAGES);
    rbt_pal_exit(exit_code);
}

__attribute__((naked, noreturn)) void _start(void) {
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call jvm_guest_main\n"
        "ud2\n");
}
