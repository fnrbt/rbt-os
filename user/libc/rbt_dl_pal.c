/* Capability-backed PAL bridge for the freestanding ELF64 dynamic loader.
 *
 * Pure C11 implementation: zero global mutable state, zero heap allocations,
 * zero Linux syscalls, zero ambient host paths.
 */
#include "rbt_dl_pal.h"

#include <limits.h>

/* --------------------------------------------------------------------------
 * Default memory / DualCodeWx vtable wired directly to user/dotnet-pal/rbt_pal.h
 * -------------------------------------------------------------------------- */

#ifndef RBT_PAL_HOST_MOCK

static void *dl_pal_def_alloc_pages(void *u, uint64_t hint_va,
                                    size_t page_count, uint32_t prot) {
    (void)u;
    return rbt_pal_alloc_pages(hint_va, page_count, prot);
}

static int dl_pal_def_free_pages(void *u, void *addr, size_t page_count) {
    (void)u;
    return rbt_pal_free_pages(addr, page_count);
}

static int64_t dl_pal_def_alloc_dual_code(void *u, uint64_t hint_va,
                                          size_t page_count, uint64_t *out_va) {
    (void)u;
    return rbt_pal_alloc_dual_code(hint_va, page_count, out_va);
}

static int dl_pal_def_write_dual_code(void *u, int64_t region_id,
                                      uint64_t offset, const void *src,
                                      size_t len) {
    (void)u;
    return rbt_pal_write_dual_code(region_id, offset, src, len);
}

static int dl_pal_def_seal_code_rx(void *u, int64_t region_id) {
    (void)u;
    return rbt_pal_seal_code_rx(region_id);
}

static const rbt_dl_pal_mem_ops_t g_default_dl_pal_mem_ops = {
    .user            = NULL,
    .alloc_pages     = dl_pal_def_alloc_pages,
    .free_pages      = dl_pal_def_free_pages,
    .alloc_dual_code = dl_pal_def_alloc_dual_code,
    .write_dual_code = dl_pal_def_write_dual_code,
    .seal_code_rx    = dl_pal_def_seal_code_rx,
};

const rbt_dl_pal_mem_ops_t *rbt_dl_pal_default_mem_ops(void) {
    return &g_default_dl_pal_mem_ops;
}

#else

const rbt_dl_pal_mem_ops_t *rbt_dl_pal_default_mem_ops(void) {
    return NULL;
}

#endif /* RBT_PAL_HOST_MOCK */

/* --------------------------------------------------------------------------
 * Internal freestanding helpers
 * -------------------------------------------------------------------------- */

static void dl_pal_zero(void *dst, size_t n) {
    uint8_t *p = (uint8_t *)dst;
    for (size_t i = 0U; i < n; i++) {
        p[i] = 0U;
    }
}

static void dl_pal_copy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0U; i < n; i++) {
        d[i] = s[i];
    }
}

static size_t dl_pal_strnlen(const char *s, size_t max_len) {
    if (s == NULL) {
        return max_len;
    }
    size_t n = 0U;
    while (n < max_len && s[n] != '\0') {
        n++;
    }
    return n;
}

static bool dl_pal_has_bad_char(const char *s, size_t len) {
    for (size_t i = 0U; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        if (c < 0x20U || c == 0x7FU || c == (unsigned char)'\\') {
            return true;
        }
    }
    return false;
}

/* Strictly validate a relative soname:
 *   - non-empty, length < RBT_DL_NAME_MAX
 *   - no leading or trailing '/'
 *   - no backslashes or ASCII control characters
 *   - no empty segments ("//"), "." or ".."
 */
static bool dl_pal_validate_soname(const char *soname, size_t *out_len) {
    if (soname == NULL) {
        return false;
    }
    size_t len = dl_pal_strnlen(soname, RBT_DL_NAME_MAX);
    if (len == 0U || len >= RBT_DL_NAME_MAX) {
        return false;
    }
    if (soname[0] == '/' || soname[len - 1U] == '/') {
        return false;
    }
    if (dl_pal_has_bad_char(soname, len)) {
        return false;
    }

    size_t i = 0U;
    while (i < len) {
        size_t start = i;
        while (i < len && soname[i] != '/') {
            i++;
        }
        size_t seg_len = i - start;
        if (seg_len == 0U) {
            return false;
        }
        if ((seg_len == 1U && soname[start] == '.') ||
            (seg_len == 2U && soname[start] == '.' && soname[start + 1U] == '.')) {
            return false;
        }
        if (i < len) {
            i++;
        }
    }

    if (out_len != NULL) {
        *out_len = len;
    }
    return true;
}

/* Validate and normalize an absolute capability-namespace library directory. */
static bool dl_pal_normalize_lib_dir(const char *dir,
                                     char *out_buf, size_t out_cap,
                                     size_t *out_len) {
    if (dir == NULL || dir[0] != '/' || out_buf == NULL || out_cap < 2U) {
        return false;
    }
    size_t len = dl_pal_strnlen(dir, RBT_POSIX_PATH_MAX);
    if (len == 0U || len >= RBT_POSIX_PATH_MAX) {
        return false;
    }
    if (dl_pal_has_bad_char(dir, len)) {
        return false;
    }

    /* Strip trailing slashes except for root "/". */
    while (len > 1U && dir[len - 1U] == '/') {
        len--;
    }
    if (len >= out_cap) {
        return false;
    }

    if (len > 1U) {
        size_t i = 1U;
        while (i < len) {
            size_t start = i;
            while (i < len && dir[i] != '/') {
                i++;
            }
            size_t seg_len = i - start;
            if (seg_len == 0U) {
                return false;
            }
            if ((seg_len == 1U && dir[start] == '.') ||
                (seg_len == 2U && dir[start] == '.' && dir[start + 1U] == '.')) {
                return false;
            }
            if (i < len) {
                i++;
            }
        }
    }

    dl_pal_copy(out_buf, dir, len);
    out_buf[len] = '\0';
    *out_len = len;
    return true;
}

static int dl_pal_posix_err_to_dl(int posix_err) {
    switch (posix_err) {
        case ENOENT:
            return RBT_DL_ERR_NOENT;
        case EACCES:
        case EPERM:
        case EROFS:
        case EISDIR:
            return RBT_DL_ERR_ACCES;
        case ENOMEM:
            return RBT_DL_ERR_NOMEM;
        case EINVAL:
        case ENAMETOOLONG:
        case EBADF:
        case ENOTDIR:
            return RBT_DL_ERR_INVAL;
        default:
            return RBT_DL_ERR_INVAL;
    }
}

static int dl_pal_read_errno(const rbt_dl_pal_ctx_t *dl_pal) {
    if (dl_pal != NULL && dl_pal->pal != NULL && dl_pal->pal->get_errno != NULL) {
        int *p = dl_pal->pal->get_errno(dl_pal->pal->user);
        if (p != NULL && *p != 0) {
            return rbt_pal_err_to_posix(*p);
        }
    }
    return 0;
}

static int dl_pal_mem_err_to_dl(const rbt_dl_pal_ctx_t *dl_pal, int fallback) {
    int pe = dl_pal_read_errno(dl_pal);
    if (pe != 0) {
        return dl_pal_posix_err_to_dl(pe);
    }
    return fallback;
}

static bool dl_pal_decode_fd(uint64_t handle, int *out_fd) {
    if (handle == 0ULL || handle > (uint64_t)INT_MAX) {
        return false;
    }
    *out_fd = (int)(handle - 1ULL);
    return true;
}

static int dl_pal_build_path(const rbt_dl_pal_ctx_t *dl_pal,
                             const char *soname, size_t soname_len,
                             char *out_path, size_t out_cap) {
    size_t dlen = dl_pal->lib_dir_len;
    bool root_dir = (dlen == 1U && dl_pal->lib_dir[0] == '/');
    size_t sep = root_dir ? 0U : 1U;

    if (dlen > out_cap || sep > out_cap - dlen) {
        return RBT_DL_ERR_INVAL;
    }
    if (soname_len >= out_cap - dlen - sep) {
        return RBT_DL_ERR_INVAL;
    }

    dl_pal_copy(out_path, dl_pal->lib_dir, dlen);
    size_t pos = dlen;
    if (!root_dir) {
        out_path[pos++] = '/';
    }
    dl_pal_copy(out_path + pos, soname, soname_len);
    out_path[pos + soname_len] = '\0';
    return RBT_DL_OK;
}

/* --------------------------------------------------------------------------
 * rbt_dl_ops_t callbacks
 * -------------------------------------------------------------------------- */

static int dl_pal_op_open_lib(void *ctx, const char *soname,
                              uint64_t *out_size, uint64_t *out_handle) {
    rbt_dl_pal_ctx_t *dl_pal = (rbt_dl_pal_ctx_t *)ctx;
    if (dl_pal == NULL || dl_pal->posix == NULL ||
        out_size == NULL || out_handle == NULL) {
        return RBT_DL_ERR_INVAL;
    }

    size_t soname_len = 0U;
    if (!dl_pal_validate_soname(soname, &soname_len)) {
        return RBT_DL_ERR_ACCES;
    }

    char full_path[RBT_POSIX_PATH_MAX];
    int rc = dl_pal_build_path(dl_pal, soname, soname_len,
                               full_path, sizeof(full_path));
    if (rc != RBT_DL_OK) {
        return rc;
    }

    /* Strictly read-only open honoring RO Packages/1 and VfsScope rights. */
    int fd = rbt_posix_open(dl_pal->posix, full_path, RBT_O_RDONLY, 0U);
    if (fd < 0) {
        return dl_pal_posix_err_to_dl(rbt_posix_errno(dl_pal->posix));
    }

    rbt_stat_t st;
    dl_pal_zero(&st, sizeof(st));
    if (rbt_posix_fstat(dl_pal->posix, fd, &st) != 0) {
        int err = dl_pal_posix_err_to_dl(rbt_posix_errno(dl_pal->posix));
        (void)rbt_posix_close(dl_pal->posix, fd);
        return err;
    }

    if ((st.st_mode & RBT_S_IFMT) != RBT_S_IFREG) {
        (void)rbt_posix_close(dl_pal->posix, fd);
        return RBT_DL_ERR_ACCES;
    }
    if (st.st_size < 0 || (uint64_t)st.st_size > RBT_DL_MAX_FILE_SIZE) {
        (void)rbt_posix_close(dl_pal->posix, fd);
        return RBT_DL_ERR_FORMAT;
    }

    *out_size = (uint64_t)st.st_size;
    *out_handle = (uint64_t)fd + 1ULL;
    return RBT_DL_OK;
}

static int dl_pal_op_read_lib(void *ctx, uint64_t handle, uint64_t offset,
                              void *dst, size_t len) {
    rbt_dl_pal_ctx_t *dl_pal = (rbt_dl_pal_ctx_t *)ctx;
    int fd = -1;
    if (dl_pal == NULL || dl_pal->posix == NULL ||
        !dl_pal_decode_fd(handle, &fd)) {
        return RBT_DL_ERR_INVAL;
    }
    if (len == 0U) {
        return RBT_DL_OK;
    }
    if (dst == NULL) {
        return RBT_DL_ERR_INVAL;
    }
    if (offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX ||
        (uint64_t)len > (uint64_t)INT64_MAX - offset) {
        return RBT_DL_ERR_INVAL;
    }

    uint8_t *out = (uint8_t *)dst;
    size_t done = 0U;
    while (done < len) {
        int64_t n = rbt_posix_pread(dl_pal->posix, fd,
                                    out + done, len - done,
                                    (int64_t)(offset + (uint64_t)done));
        if (n < 0) {
            return dl_pal_posix_err_to_dl(rbt_posix_errno(dl_pal->posix));
        }
        if (n == 0) {
            return RBT_DL_ERR_FORMAT;
        }
        done += (size_t)n;
    }
    return RBT_DL_OK;
}

static int dl_pal_op_close_lib(void *ctx, uint64_t handle) {
    rbt_dl_pal_ctx_t *dl_pal = (rbt_dl_pal_ctx_t *)ctx;
    int fd = -1;
    if (dl_pal == NULL || dl_pal->posix == NULL ||
        !dl_pal_decode_fd(handle, &fd)) {
        return RBT_DL_ERR_INVAL;
    }
    if (rbt_posix_close(dl_pal->posix, fd) != 0) {
        return dl_pal_posix_err_to_dl(rbt_posix_errno(dl_pal->posix));
    }
    return RBT_DL_OK;
}

static int dl_pal_op_alloc_dual_code(void *ctx, uint64_t page_count,
                                     uint64_t *out_region_id,
                                     uint64_t *out_rx_va) {
    rbt_dl_pal_ctx_t *dl_pal = (rbt_dl_pal_ctx_t *)ctx;
    if (dl_pal == NULL || dl_pal->mem == NULL ||
        dl_pal->mem->alloc_dual_code == NULL ||
        out_region_id == NULL || out_rx_va == NULL ||
        page_count == 0ULL || page_count > (uint64_t)SIZE_MAX) {
        return RBT_DL_ERR_INVAL;
    }

    uint64_t rx_va = 0ULL;
    int64_t rid = dl_pal->mem->alloc_dual_code(dl_pal->mem->user, 0ULL,
                                               (size_t)page_count, &rx_va);
    if (rid < 0 || rx_va == 0ULL) {
        return dl_pal_mem_err_to_dl(dl_pal, RBT_DL_ERR_NOMEM);
    }

    *out_region_id = (uint64_t)rid;
    *out_rx_va = rx_va;
    return RBT_DL_OK;
}

static int dl_pal_op_write_dual_code(void *ctx, uint64_t region_id,
                                     uint64_t offset, const void *src,
                                     size_t len) {
    rbt_dl_pal_ctx_t *dl_pal = (rbt_dl_pal_ctx_t *)ctx;
    if (dl_pal == NULL || dl_pal->mem == NULL ||
        dl_pal->mem->write_dual_code == NULL ||
        region_id > (uint64_t)INT64_MAX) {
        return RBT_DL_ERR_INVAL;
    }
    if (len == 0U) {
        return RBT_DL_OK;
    }
    if (src == NULL) {
        return RBT_DL_ERR_INVAL;
    }

    int rc = dl_pal->mem->write_dual_code(dl_pal->mem->user,
                                          (int64_t)region_id, offset, src, len);
    if (rc != 0) {
        return dl_pal_mem_err_to_dl(dl_pal, RBT_DL_ERR_ACCES);
    }
    return RBT_DL_OK;
}

static int dl_pal_op_seal_code_rx(void *ctx, uint64_t region_id) {
    rbt_dl_pal_ctx_t *dl_pal = (rbt_dl_pal_ctx_t *)ctx;
    if (dl_pal == NULL || dl_pal->mem == NULL ||
        dl_pal->mem->seal_code_rx == NULL ||
        region_id > (uint64_t)INT64_MAX) {
        return RBT_DL_ERR_INVAL;
    }

    int rc = dl_pal->mem->seal_code_rx(dl_pal->mem->user, (int64_t)region_id);
    if (rc != 0) {
        return dl_pal_mem_err_to_dl(dl_pal, RBT_DL_ERR_ACCES);
    }
    return RBT_DL_OK;
}

static int dl_pal_op_alloc_data(void *ctx, uint64_t page_count,
                                uint64_t *out_va) {
    rbt_dl_pal_ctx_t *dl_pal = (rbt_dl_pal_ctx_t *)ctx;
    if (dl_pal == NULL || dl_pal->mem == NULL ||
        dl_pal->mem->alloc_pages == NULL || out_va == NULL ||
        page_count == 0ULL || page_count > (uint64_t)SIZE_MAX) {
        return RBT_DL_ERR_INVAL;
    }

    void *ptr = dl_pal->mem->alloc_pages(dl_pal->mem->user, 0ULL,
                                         (size_t)page_count,
                                         RBT_PROT_READWRITE);
    if (ptr == NULL) {
        return dl_pal_mem_err_to_dl(dl_pal, RBT_DL_ERR_NOMEM);
    }

    *out_va = (uint64_t)(uintptr_t)ptr;
    return RBT_DL_OK;
}

static int dl_pal_op_free_data(void *ctx, uint64_t va, uint64_t page_count) {
    rbt_dl_pal_ctx_t *dl_pal = (rbt_dl_pal_ctx_t *)ctx;
    if (dl_pal == NULL || dl_pal->mem == NULL ||
        dl_pal->mem->free_pages == NULL ||
        va == 0ULL || page_count == 0ULL || page_count > (uint64_t)SIZE_MAX) {
        return RBT_DL_ERR_INVAL;
    }

    int rc = dl_pal->mem->free_pages(dl_pal->mem->user,
                                     (void *)(uintptr_t)va,
                                     (size_t)page_count);
    if (rc != 0) {
        return dl_pal_mem_err_to_dl(dl_pal, RBT_DL_ERR_INVAL);
    }
    return RBT_DL_OK;
}

/* --------------------------------------------------------------------------
 * Public API
 * -------------------------------------------------------------------------- */

int rbt_dl_pal_init(rbt_dl_pal_ctx_t *dl_pal,
                    rbt_posix_ctx_t *posix,
                    const rbt_pal_backend_t *pal,
                    const rbt_dl_pal_mem_ops_t *mem,
                    const char *lib_dir) {
    if (dl_pal == NULL || posix == NULL) {
        return RBT_DL_ERR_INVAL;
    }

    const rbt_pal_backend_t *resolved_pal =
        pal != NULL ? pal : rbt_pal_default_backend();
    const rbt_dl_pal_mem_ops_t *resolved_mem =
        mem != NULL ? mem : rbt_dl_pal_default_mem_ops();
    if (resolved_pal == NULL || resolved_mem == NULL) {
        return RBT_DL_ERR_INVAL;
    }
    if (resolved_mem->alloc_pages == NULL ||
        resolved_mem->free_pages == NULL ||
        resolved_mem->alloc_dual_code == NULL ||
        resolved_mem->write_dual_code == NULL ||
        resolved_mem->seal_code_rx == NULL) {
        return RBT_DL_ERR_INVAL;
    }

    const char *dir = (lib_dir != NULL && lib_dir[0] != '\0')
                          ? lib_dir
                          : RBT_DL_PAL_DEFAULT_LIB_DIR;
    char norm_dir[RBT_POSIX_PATH_MAX];
    size_t norm_len = 0U;
    if (!dl_pal_normalize_lib_dir(dir, norm_dir, sizeof(norm_dir), &norm_len)) {
        return RBT_DL_ERR_INVAL;
    }

    dl_pal_zero(dl_pal, sizeof(*dl_pal));
    dl_pal->posix = posix;
    dl_pal->pal = resolved_pal;
    dl_pal->mem = resolved_mem;
    dl_pal_copy(dl_pal->lib_dir, norm_dir, norm_len + 1U);
    dl_pal->lib_dir_len = norm_len;
    return RBT_DL_OK;
}

rbt_dl_ops_t rbt_dl_pal_ops(rbt_dl_pal_ctx_t *dl_pal) {
    rbt_dl_ops_t ops;
    dl_pal_zero(&ops, sizeof(ops));
    if (dl_pal == NULL) {
        return ops;
    }

    ops.ctx             = dl_pal;
    ops.open_lib        = dl_pal_op_open_lib;
    ops.read_lib        = dl_pal_op_read_lib;
    ops.close_lib       = dl_pal_op_close_lib;
    ops.alloc_dual_code = dl_pal_op_alloc_dual_code;
    ops.write_dual_code = dl_pal_op_write_dual_code;
    ops.seal_code_rx    = dl_pal_op_seal_code_rx;
    ops.alloc_data      = dl_pal_op_alloc_data;
    ops.free_data       = dl_pal_op_free_data;
    return ops;
}
