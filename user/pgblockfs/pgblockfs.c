/* PgBlockFs implementation — pure freestanding-friendly C11.
 *
 * Zero raw syscalls, zero libc heap/file I/O, zero page cache, zero data
 * journaling, A/B double-buffered superblock + flat file/extent table with
 * CRC32C (Castagnoli) integrity checking and O(1) extent address translation.
 */
#include "pgblockfs.h"

/* Compile-time layout sanity checks. */
_Static_assert(PGBLK_BLOCK_SIZE == 4096U, "block size must be 4 KiB");
_Static_assert(PGFS_BLCKSZ == 8192U, "BLCKSZ must be 8 KiB");
_Static_assert((PGFS_DATA_START_LBA % PGFS_BLOCKS_PER_PAGE) == 0ULL,
               "data region must start on an 8 KiB boundary");
_Static_assert(PGFS_TABLE_DISK_BYTES == (PGFS_TABLE_BLOCKS * PGBLK_BLOCK_SIZE),
               "table size must match PGFS_TABLE_BLOCKS exactly");
_Static_assert(PGFS_MAX_PATH + (PGFS_MAX_EXTENTS_PER_FILE * 4U) + 64U == PGFS_FILE_REC_DISK_BYTES,
               "on-disk record layout must equal PGFS_FILE_REC_DISK_BYTES");

/* On-disk superblock field offsets (bytes within 4 KiB block). */
#define SB_OFF_MAGIC            0U   /* u64 */
#define SB_OFF_VERSION          8U   /* u32 */
#define SB_OFF_BLOCK_SIZE       12U  /* u32 */
#define SB_OFF_ALLOC_GRAN       16U  /* u32 */
#define SB_OFF_ACTIVE_SLOT      20U  /* u32 */
#define SB_OFF_GENERATION       24U  /* u64 */
#define SB_OFF_TOTAL_BLOCKS     32U  /* u64 */
#define SB_OFF_TABLE_START_LBA  40U  /* u64 */
#define SB_OFF_TABLE_BLOCKS     48U  /* u32 */
#define SB_OFF_MAX_FILES        52U  /* u32 */
#define SB_OFF_DATA_START_LBA   56U  /* u64 */
#define SB_OFF_NEXT_FILE_ID     64U  /* u64 */
#define SB_OFF_TABLE_CRC32C     72U  /* u32 */
#define SB_OFF_FILE_COUNT       76U  /* u32 */
#define SB_OFF_SB_CRC32C        80U  /* u32 */

/* On-disk file record offsets (bytes within 512-byte record). */
#define REC_OFF_FILE_ID         0U   /* u64 */
#define REC_OFF_SIZE            8U   /* u64 */
#define REC_OFF_FLAGS           16U  /* u32 */
#define REC_OFF_CLASS           20U  /* u32 */
#define REC_OFF_FIRST_EXT_BLKS  24U  /* u32 */
#define REC_OFF_STRIDE_BLKS     28U  /* u32 */
#define REC_OFF_EXTENT_COUNT    32U  /* u32 */
#define REC_OFF_RESERVED        36U  /* u32 */
/* 40..63 reserved zero */
#define REC_OFF_PATH            64U  /* char[128] */
#define REC_OFF_EXTENTS         192U /* uint32_t[80] = 320 bytes -> 512 total */

/* --------------------------------------------------------------------------
 * Minimal freestanding memory & string primitives
 * -------------------------------------------------------------------------- */

static uint8_t *pf_scratch(pgfs_t *fs) {
    uintptr_t base = (uintptr_t)fs->scratch_raw;
    uintptr_t mask = (uintptr_t)(PGBLK_BLOCK_SIZE - 1U);
    return (uint8_t *)((base + mask) & ~mask);
}

static void pf_zero(void *dst, size_t n) {
    uint8_t *p = (uint8_t *)dst;
    for (size_t i = 0; i < n; ++i) {
        p[i] = 0U;
    }
}

static void pf_copy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0; i < n; ++i) {
        d[i] = s[i];
    }
}

static size_t pf_strlen(const char *s) {
    size_t n = 0U;
    while (s[n] != '\0') {
        ++n;
    }
    return n;
}

static int pf_strcmp(const char *a, const char *b) {
    size_t i = 0U;
    while (a[i] != '\0' && b[i] != '\0') {
        if (a[i] != b[i]) {
            return (int)((uint8_t)a[i]) - (int)((uint8_t)b[i]);
        }
        ++i;
    }
    return (int)((uint8_t)a[i]) - (int)((uint8_t)b[i]);
}

static int pf_strncmp(const char *a, const char *b, size_t n) {
    for (size_t i = 0U; i < n; ++i) {
        if (a[i] != b[i]) {
            return (int)((uint8_t)a[i]) - (int)((uint8_t)b[i]);
        }
        if (a[i] == '\0') {
            return 0;
        }
    }
    return 0;
}

static bool pf_is_digit(char c) {
    return c >= '0' && c <= '9';
}

static bool pf_is_all_digits(const char *s) {
    if (s[0] == '\0') {
        return false;
    }
    for (size_t i = 0U; s[i] != '\0'; ++i) {
        if (!pf_is_digit(s[i])) {
            return false;
        }
    }
    return true;
}

/* --------------------------------------------------------------------------
 * Little-endian encoding & CRC32C (Castagnoli, reflected poly 0x82F63B78)
 * -------------------------------------------------------------------------- */

static uint32_t read_u32_le(const uint8_t *buf, size_t off) {
    return ((uint32_t)buf[off]) |
           ((uint32_t)buf[off + 1U] << 8) |
           ((uint32_t)buf[off + 2U] << 16) |
           ((uint32_t)buf[off + 3U] << 24);
}

static void write_u32_le(uint8_t *buf, size_t off, uint32_t v) {
    buf[off]      = (uint8_t)(v & 0xFFU);
    buf[off + 1U] = (uint8_t)((v >> 8) & 0xFFU);
    buf[off + 2U] = (uint8_t)((v >> 16) & 0xFFU);
    buf[off + 3U] = (uint8_t)((v >> 24) & 0xFFU);
}

static uint64_t read_u64_le(const uint8_t *buf, size_t off) {
    uint64_t lo = (uint64_t)read_u32_le(buf, off);
    uint64_t hi = (uint64_t)read_u32_le(buf, off + 4U);
    return lo | (hi << 32);
}

static void write_u64_le(uint8_t *buf, size_t off, uint64_t v) {
    write_u32_le(buf, off, (uint32_t)(v & 0xFFFFFFFFULL));
    write_u32_le(buf, off + 4U, (uint32_t)(v >> 32));
}

uint32_t pgfs_crc32c_update(uint32_t crc, const void *data, size_t len) {
    const uint8_t *p = (const uint8_t *)data;
    for (size_t i = 0U; i < len; ++i) {
        crc ^= (uint32_t)p[i];
        for (int b = 0; b < 8; ++b) {
            uint32_t mask = (uint32_t)-(int32_t)(crc & 1U);
            crc = (crc >> 1) ^ (0x82F63B78U & mask);
        }
    }
    return crc;
}

uint32_t pgfs_crc32c(const void *data, size_t len) {
    return pgfs_crc32c_update(0xFFFFFFFFU, data, len) ^ 0xFFFFFFFFU;
}

static bool is_pow2_u32(uint32_t v) {
    return v != 0U && (v & (v - 1U)) == 0U;
}

static uint64_t align_up_u64(uint64_t v, uint64_t align) {
    uint64_t rem = v % align;
    return rem == 0ULL ? v : (v + (align - rem));
}

static uint64_t table_slot_lba(uint32_t slot) {
    return slot == 0U ? PGFS_TABLE_SLOT_A_LBA : PGFS_TABLE_SLOT_B_LBA;
}

static uint64_t sb_slot_lba(uint32_t slot) {
    return slot == 0U ? PGFS_SB_SLOT_A_LBA : PGFS_SB_SLOT_B_LBA;
}

/* --------------------------------------------------------------------------
 * Path normalization & classification
 * -------------------------------------------------------------------------- */

static int normalize_path(const char *in, char out[PGFS_MAX_PATH], bool allow_empty) {
    if (in == NULL) {
        return -PGFS_EINVAL;
    }

    size_t i = 0U;
    size_t o = 0U;

    while (in[i] == '/') {
        ++i;
    }

    while (in[i] != '\0') {
        /* Collapse repeated slashes */
        if (in[i] == '/') {
            if (o > 0U && out[o - 1U] != '/') {
                if (o + 1U >= PGFS_MAX_PATH) {
                    return -PGFS_ENAMETOOLONG;
                }
                out[o++] = '/';
            }
            while (in[i] == '/') {
                ++i;
            }
            continue;
        }

        /* Extract next path component */
        size_t start = i;
        while (in[i] != '\0' && in[i] != '/') {
            ++i;
        }
        size_t clen = i - start;

        if (clen == 1U && in[start] == '.') {
            continue;
        }
        if (clen == 2U && in[start] == '.' && in[start + 1U] == '.') {
            return -PGFS_EINVAL;
        }
        if (o > 0U && out[o - 1U] != '/') {
            if (o + 1U >= PGFS_MAX_PATH) {
                return -PGFS_ENAMETOOLONG;
            }
            out[o++] = '/';
        }
        if (o + clen >= PGFS_MAX_PATH) {
            return -PGFS_ENAMETOOLONG;
        }
        for (size_t k = 0U; k < clen; ++k) {
            out[o++] = in[start + k];
        }
    }

    /* Strip trailing slash */
    if (o > 0U && out[o - 1U] == '/') {
        --o;
    }
    out[o] = '\0';

    if (o == 0U && !allow_empty) {
        return -PGFS_EINVAL;
    }
    return PGFS_OK;
}

static const char *path_basename(const char *path) {
    const char *base = path;
    for (size_t i = 0U; path[i] != '\0'; ++i) {
        if (path[i] == '/') {
            base = path + i + 1U;
        }
    }
    return base;
}

static bool has_slash(const char *s) {
    for (size_t i = 0U; s[i] != '\0'; ++i) {
        if (s[i] == '/') {
            return true;
        }
    }
    return false;
}

static void classify_path(const char *path,
                          uint32_t *out_class,
                          uint32_t *out_first_blocks,
                          uint32_t *out_stride_blocks) {
    /* Direct child of pg_wal/ (not pg_wal/archive_status/...) gets 16 MiB slabs. */
    if (pf_strncmp(path, "pg_wal/", 7U) == 0 && !has_slash(path + 7U)) {
        *out_class = PGFS_CLASS_WAL;
        *out_first_blocks = PGFS_EXT_WAL_BLOCKS;
        *out_stride_blocks = PGFS_EXT_WAL_BLOCKS;
        return;
    }

    /* Numeric relation files under base/<dboid>/<relfilenode> or global/<relfilenode>
     * (excluding global/pg_control, PG_VERSION, *.conf, etc.) get 64 KiB initial
     * extent + 1 MiB subsequent contiguous extents.
     */
    const char *base = path_basename(path);
    if ((pf_strncmp(path, "base/", 5U) == 0 || pf_strncmp(path, "global/", 7U) == 0) &&
        pf_is_all_digits(base)) {
        *out_class = PGFS_CLASS_RELATION;
        *out_first_blocks = PGFS_EXT_SMALL_BLOCKS;
        *out_stride_blocks = PGFS_EXT_REL_BLOCKS;
        return;
    }

    /* Everything else (PG_VERSION, global/pg_control, postgresql.conf, pg_xact/...,
     * archive_status/..., etc.) uses coarse 64 KiB extents.
     */
    *out_class = PGFS_CLASS_SMALL;
    *out_first_blocks = PGFS_EXT_SMALL_BLOCKS;
    *out_stride_blocks = PGFS_EXT_SMALL_BLOCKS;
}

/* --------------------------------------------------------------------------
 * Extent math — O(1) (file_rec, offset) -> (LBA, contiguous_blocks)
 * -------------------------------------------------------------------------- */

static uint32_t extent_block_count(const pgfs_file_rec_t *rec, uint32_t ext_idx) {
    return ext_idx == 0U ? rec->first_ext_blocks : rec->stride_blocks;
}

static uint64_t total_allocated_blocks(const pgfs_file_rec_t *rec) {
    if (rec->extent_count == 0U) {
        return 0ULL;
    }
    return (uint64_t)rec->first_ext_blocks +
           (uint64_t)(rec->extent_count - 1U) * (uint64_t)rec->stride_blocks;
}

static uint32_t required_extents_for_size(const pgfs_file_rec_t *rec, uint64_t size) {
    if (size == 0ULL) {
        return 0U;
    }
    uint64_t first_bytes = (uint64_t)rec->first_ext_blocks * PGBLK_BLOCK_SIZE;
    if (size <= first_bytes) {
        return 1U;
    }
    uint64_t stride_bytes = (uint64_t)rec->stride_blocks * PGBLK_BLOCK_SIZE;
    uint64_t rem = size - first_bytes;
    uint64_t extra = (rem + stride_bytes - 1ULL) / stride_bytes;
    if (1ULL + extra > 0xFFFFFFFFULL) {
        return 0xFFFFFFFFU;
    }
    return (uint32_t)(1ULL + extra);
}

static int map_offset_to_lba(const pgfs_file_rec_t *rec,
                             uint64_t offset,
                             uint64_t *out_lba,
                             uint32_t *out_contig_blocks) {
    uint64_t first_bytes = (uint64_t)rec->first_ext_blocks * PGBLK_BLOCK_SIZE;
    uint64_t stride_bytes = (uint64_t)rec->stride_blocks * PGBLK_BLOCK_SIZE;
    uint32_t ext_idx;
    uint64_t off_in_ext;
    uint32_t ext_blocks;

    if (offset < first_bytes) {
        ext_idx = 0U;
        off_in_ext = offset;
        ext_blocks = rec->first_ext_blocks;
    } else {
        uint64_t adj = offset - first_bytes;
        uint64_t idx64 = 1ULL + (adj / stride_bytes);
        if (idx64 >= PGFS_MAX_EXTENTS_PER_FILE) {
            return -PGFS_ENOSPC;
        }
        ext_idx = (uint32_t)idx64;
        off_in_ext = adj % stride_bytes;
        ext_blocks = rec->stride_blocks;
    }

    if (ext_idx >= rec->extent_count) {
        return -PGFS_ENOENT;
    }

    uint32_t blk_in_ext = (uint32_t)(off_in_ext / PGBLK_BLOCK_SIZE);
    *out_lba = (uint64_t)rec->extents[ext_idx] + (uint64_t)blk_in_ext;
    *out_contig_blocks = ext_blocks - blk_in_ext;
    return PGFS_OK;
}

/* --------------------------------------------------------------------------
 * Free-range allocator (rebuilt from active table on mount — single source
 * of truth, zero leaked blocks across crashes)
 * -------------------------------------------------------------------------- */

static void free_range_insert(pgfs_t *fs, uint64_t start_lba, uint64_t count) {
    if (count == 0ULL) {
        return;
    }
    uint64_t end_lba = start_lba + count;

    /* Find insertion position keeping ranges sorted by start_lba. */
    uint32_t pos = 0U;
    while (pos < fs->free_range_count && fs->free_ranges[pos].start_lba < start_lba) {
        ++pos;
    }

    bool merge_prev = (pos > 0U &&
                       fs->free_ranges[pos - 1U].start_lba + fs->free_ranges[pos - 1U].block_count == start_lba);
    bool merge_next = (pos < fs->free_range_count &&
                       end_lba == fs->free_ranges[pos].start_lba);

    if (merge_prev && merge_next) {
        fs->free_ranges[pos - 1U].block_count += count + fs->free_ranges[pos].block_count;
        for (uint32_t i = pos; i + 1U < fs->free_range_count; ++i) {
            fs->free_ranges[i] = fs->free_ranges[i + 1U];
        }
        --fs->free_range_count;
    } else if (merge_prev) {
        fs->free_ranges[pos - 1U].block_count += count;
    } else if (merge_next) {
        fs->free_ranges[pos].start_lba = start_lba;
        fs->free_ranges[pos].block_count += count;
    } else if (fs->free_range_count < PGFS_MAX_FREE_RANGES) {
        for (uint32_t i = fs->free_range_count; i > pos; --i) {
            fs->free_ranges[i] = fs->free_ranges[i - 1U];
        }
        fs->free_ranges[pos].start_lba = start_lba;
        fs->free_ranges[pos].block_count = count;
        ++fs->free_range_count;
    } else {
        fs->free_list_overflow = true;
    }
}

static void free_range_subtract(pgfs_t *fs, uint64_t used_start, uint64_t used_count) {
    uint64_t used_end = used_start + used_count;
    uint32_t i = 0U;
    while (i < fs->free_range_count) {
        uint64_t rs = fs->free_ranges[i].start_lba;
        uint64_t re = rs + fs->free_ranges[i].block_count;

        if (re <= used_start || rs >= used_end) {
            ++i;
            continue;
        }
        if (used_start <= rs && used_end >= re) {
            /* Fully consumed */
            for (uint32_t k = i; k + 1U < fs->free_range_count; ++k) {
                fs->free_ranges[k] = fs->free_ranges[k + 1U];
            }
            --fs->free_range_count;
            continue;
        }
        if (used_start <= rs) {
            /* Trim left */
            fs->free_ranges[i].start_lba = used_end;
            fs->free_ranges[i].block_count = re - used_end;
            ++i;
            continue;
        }
        if (used_end >= re) {
            /* Trim right */
            fs->free_ranges[i].block_count = used_start - rs;
            ++i;
            continue;
        }
        /* Split middle */
        fs->free_ranges[i].block_count = used_start - rs;
        if (fs->free_range_count < PGFS_MAX_FREE_RANGES) {
            for (uint32_t k = fs->free_range_count; k > i + 1U; --k) {
                fs->free_ranges[k] = fs->free_ranges[k - 1U];
            }
            fs->free_ranges[i + 1U].start_lba = used_end;
            fs->free_ranges[i + 1U].block_count = re - used_end;
            ++fs->free_range_count;
        } else {
            fs->free_list_overflow = true;
        }
        i += 2U;
    }
}

static void rebuild_free_list(pgfs_t *fs) {
    fs->free_range_count = 0U;
    fs->free_list_overflow = false;
    if (fs->total_blocks > fs->data_start_lba) {
        fs->free_ranges[0].start_lba = fs->data_start_lba;
        fs->free_ranges[0].block_count = fs->total_blocks - fs->data_start_lba;
        fs->free_range_count = 1U;
    }
    for (uint32_t i = 0U; i < PGFS_MAX_FILES; ++i) {
        const pgfs_file_rec_t *rec = &fs->files[i];
        if ((rec->flags & PGFS_REC_IN_USE) == 0U || (rec->flags & PGFS_REC_DIR) != 0U) {
            continue;
        }
        for (uint32_t e = 0U; e < rec->extent_count; ++e) {
            uint64_t start = (uint64_t)rec->extents[e];
            uint64_t count = (uint64_t)extent_block_count(rec, e);
            free_range_subtract(fs, start, count);
        }
    }
}

static bool overlaps_any_extent(const pgfs_t *fs, uint64_t start, uint64_t end, uint64_t *jump_to) {
    for (uint32_t i = 0U; i < PGFS_MAX_FILES; ++i) {
        const pgfs_file_rec_t *rec = &fs->files[i];
        if ((rec->flags & PGFS_REC_IN_USE) == 0U || (rec->flags & PGFS_REC_DIR) != 0U) {
            continue;
        }
        for (uint32_t e = 0U; e < rec->extent_count; ++e) {
            uint64_t es = (uint64_t)rec->extents[e];
            uint64_t ee = es + (uint64_t)extent_block_count(rec, e);
            if (start < ee && end > es) {
                *jump_to = align_up_u64(ee, PGFS_BLOCKS_PER_PAGE);
                return true;
            }
        }
    }
    return false;
}

static int alloc_contiguous_extent(pgfs_t *fs, uint32_t need_blocks, uint32_t *out_lba) {
    if (need_blocks == 0U || (need_blocks % PGFS_BLOCKS_PER_PAGE) != 0U) {
        return -PGFS_EINVAL;
    }

    if (fs->free_list_overflow) {
        rebuild_free_list(fs);
    }

    /* Fast path: first-fit in sorted free range list starting at/after alloc_hint_lba,
     * then wrapping from beginning.
     */
    for (int pass = 0; pass < 2; ++pass) {
        for (uint32_t i = 0U; i < fs->free_range_count; ++i) {
            uint64_t rs = align_up_u64(fs->free_ranges[i].start_lba, PGFS_BLOCKS_PER_PAGE);
            uint64_t re = fs->free_ranges[i].start_lba + fs->free_ranges[i].block_count;
            if (pass == 0 && rs < fs->alloc_hint_lba && re >= fs->alloc_hint_lba + need_blocks) {
                rs = align_up_u64(fs->alloc_hint_lba, PGFS_BLOCKS_PER_PAGE);
            } else if (pass == 0 && rs < fs->alloc_hint_lba) {
                continue;
            }
            if (rs >= re || (re - rs) < (uint64_t)need_blocks) {
                continue;
            }
            if (rs > 0xFFFFFFFFULL) {
                return -PGFS_ENOSPC;
            }
            free_range_subtract(fs, rs, (uint64_t)need_blocks);
            fs->alloc_hint_lba = rs + (uint64_t)need_blocks;
            *out_lba = (uint32_t)rs;
            return PGFS_OK;
        }
    }

    /* Exact fallback scan if free list overflowed. */
    if (fs->free_list_overflow) {
        uint64_t cand = align_up_u64(fs->data_start_lba, PGFS_BLOCKS_PER_PAGE);
        while (cand + (uint64_t)need_blocks <= fs->total_blocks) {
            uint64_t jump = cand;
            if (!overlaps_any_extent(fs, cand, cand + (uint64_t)need_blocks, &jump)) {
                if (cand > 0xFFFFFFFFULL) {
                    return -PGFS_ENOSPC;
                }
                fs->alloc_hint_lba = cand + (uint64_t)need_blocks;
                *out_lba = (uint32_t)cand;
                return PGFS_OK;
            }
            cand = jump;
        }
    }

    return -PGFS_ENOSPC;
}

/* --------------------------------------------------------------------------
 * Superblock & flat table serialization (A/B double-buffered + CRC32C)
 * -------------------------------------------------------------------------- */

static void encode_file_rec(const pgfs_file_rec_t *rec, uint8_t dst[PGFS_FILE_REC_DISK_BYTES]) {
    pf_zero(dst, PGFS_FILE_REC_DISK_BYTES);
    write_u64_le(dst, REC_OFF_FILE_ID, rec->file_id);
    write_u64_le(dst, REC_OFF_SIZE, rec->size);
    write_u32_le(dst, REC_OFF_FLAGS, rec->flags);
    write_u32_le(dst, REC_OFF_CLASS, rec->file_class);
    write_u32_le(dst, REC_OFF_FIRST_EXT_BLKS, rec->first_ext_blocks);
    write_u32_le(dst, REC_OFF_STRIDE_BLKS, rec->stride_blocks);
    write_u32_le(dst, REC_OFF_EXTENT_COUNT, rec->extent_count);
    write_u32_le(dst, REC_OFF_RESERVED, rec->reserved);
    pf_copy(dst + REC_OFF_PATH, rec->path, PGFS_MAX_PATH);
    dst[REC_OFF_PATH + PGFS_MAX_PATH - 1U] = '\0';
    for (uint32_t e = 0U; e < PGFS_MAX_EXTENTS_PER_FILE; ++e) {
        write_u32_le(dst, REC_OFF_EXTENTS + (e * 4U), rec->extents[e]);
    }
}

static bool decode_file_rec(const uint8_t src[PGFS_FILE_REC_DISK_BYTES],
                            pgfs_file_rec_t *rec,
                            uint64_t data_start_lba,
                            uint64_t total_blocks) {
    pf_zero(rec, sizeof(*rec));
    rec->flags = read_u32_le(src, REC_OFF_FLAGS);
    if ((rec->flags & PGFS_REC_IN_USE) == 0U) {
        return true;
    }

    rec->file_id = read_u64_le(src, REC_OFF_FILE_ID);
    rec->size = read_u64_le(src, REC_OFF_SIZE);
    rec->file_class = read_u32_le(src, REC_OFF_CLASS);
    rec->first_ext_blocks = read_u32_le(src, REC_OFF_FIRST_EXT_BLKS);
    rec->stride_blocks = read_u32_le(src, REC_OFF_STRIDE_BLKS);
    rec->extent_count = read_u32_le(src, REC_OFF_EXTENT_COUNT);
    rec->reserved = read_u32_le(src, REC_OFF_RESERVED);

    pf_copy(rec->path, src + REC_OFF_PATH, PGFS_MAX_PATH);
    if (rec->path[PGFS_MAX_PATH - 1U] != '\0' || rec->path[0] == '\0') {
        return false;
    }
    if (rec->extent_count > PGFS_MAX_EXTENTS_PER_FILE) {
        return false;
    }

    if ((rec->flags & PGFS_REC_DIR) == 0U) {
        if (!is_pow2_u32(rec->first_ext_blocks) || !is_pow2_u32(rec->stride_blocks) ||
            (rec->first_ext_blocks % PGFS_BLOCKS_PER_PAGE) != 0U ||
            (rec->stride_blocks % PGFS_BLOCKS_PER_PAGE) != 0U) {
            return false;
        }
        for (uint32_t e = 0U; e < rec->extent_count; ++e) {
            uint32_t lba = read_u32_le(src, REC_OFF_EXTENTS + (e * 4U));
            uint64_t len = (uint64_t)extent_block_count(rec, e);
            if ((lba % PGFS_BLOCKS_PER_PAGE) != 0U ||
                (uint64_t)lba < data_start_lba ||
                (uint64_t)lba + len > total_blocks) {
                return false;
            }
            rec->extents[e] = lba;
        }
    }
    return true;
}

static uint32_t count_active_files(const pgfs_t *fs) {
    uint32_t count = 0U;
    for (uint32_t i = 0U; i < PGFS_MAX_FILES; ++i) {
        if ((fs->files[i].flags & PGFS_REC_IN_USE) != 0U) {
            ++count;
        }
    }
    return count;
}

typedef struct parsed_sb {
    uint32_t active_slot;
    uint64_t generation;
    uint64_t total_blocks;
    uint64_t table_start_lba;
    uint64_t data_start_lba;
    uint64_t next_file_id;
    uint32_t table_crc32c;
    uint32_t file_count;
} parsed_sb_t;

static bool parse_superblock(const uint8_t buf[PGBLK_BLOCK_SIZE],
                             uint32_t expected_slot,
                             uint64_t dev_total_blocks,
                             parsed_sb_t *out) {
    uint64_t magic = read_u64_le(buf, SB_OFF_MAGIC);
    uint32_t ver = read_u32_le(buf, SB_OFF_VERSION);
    uint32_t bsz = read_u32_le(buf, SB_OFF_BLOCK_SIZE);
    uint32_t agran = read_u32_le(buf, SB_OFF_ALLOC_GRAN);
    uint32_t slot = read_u32_le(buf, SB_OFF_ACTIVE_SLOT);
    uint64_t gen = read_u64_le(buf, SB_OFF_GENERATION);
    uint64_t total = read_u64_le(buf, SB_OFF_TOTAL_BLOCKS);
    uint64_t tstart = read_u64_le(buf, SB_OFF_TABLE_START_LBA);
    uint32_t tblks = read_u32_le(buf, SB_OFF_TABLE_BLOCKS);
    uint32_t mfiles = read_u32_le(buf, SB_OFF_MAX_FILES);
    uint64_t dstart = read_u64_le(buf, SB_OFF_DATA_START_LBA);
    uint64_t next_id = read_u64_le(buf, SB_OFF_NEXT_FILE_ID);
    uint32_t tcrc = read_u32_le(buf, SB_OFF_TABLE_CRC32C);
    uint32_t fcnt = read_u32_le(buf, SB_OFF_FILE_COUNT);
    uint32_t scrc = read_u32_le(buf, SB_OFF_SB_CRC32C);

    if (magic != PGFS_SB_MAGIC || ver != PGFS_SB_VERSION ||
        bsz != PGBLK_BLOCK_SIZE || agran != PGFS_BLCKSZ ||
        slot != expected_slot || gen == 0ULL ||
        tblks != PGFS_TABLE_BLOCKS || mfiles != PGFS_MAX_FILES ||
        tstart != table_slot_lba(expected_slot) ||
        dstart != PGFS_DATA_START_LBA ||
        total <= dstart || total > dev_total_blocks ||
        fcnt > PGFS_MAX_FILES || next_id == 0ULL) {
        return false;
    }

    uint32_t calc = pgfs_crc32c(buf, SB_OFF_SB_CRC32C);
    if (calc != scrc) {
        return false;
    }

    out->active_slot = slot;
    out->generation = gen;
    out->total_blocks = total;
    out->table_start_lba = tstart;
    out->data_start_lba = dstart;
    out->next_file_id = next_id;
    out->table_crc32c = tcrc;
    out->file_count = fcnt;
    return true;
}

static int commit_metadata(pgfs_t *fs, bool force) {
    if (!force && !fs->meta_dirty) {
        return PGFS_OK;
    }

    uint32_t new_slot = (fs->generation == 0ULL) ? 0U : (fs->active_slot ^ 1U);
    uint64_t new_gen = fs->generation + 1ULL;
    uint64_t tstart = table_slot_lba(new_slot);
    uint32_t recs_per_blk = PGBLK_BLOCK_SIZE / PGFS_FILE_REC_DISK_BYTES; /* 8 */

    /* Step 1: Write full flat table into the INACTIVE slot while computing CRC32C. */
    uint32_t crc = 0xFFFFFFFFU;
    for (uint32_t blk = 0U; blk < PGFS_TABLE_BLOCKS; ++blk) {
        for (uint32_t r = 0U; r < recs_per_blk; ++r) {
            uint32_t idx = blk * recs_per_blk + r;
            encode_file_rec(&fs->files[idx], pf_scratch(fs) + (r * PGFS_FILE_REC_DISK_BYTES));
        }
        crc = pgfs_crc32c_update(crc, pf_scratch(fs), PGBLK_BLOCK_SIZE);
        if (fs->dev.write_blocks(fs->dev.ctx, tstart + blk, 1U, pf_scratch(fs)) != 0) {
            return -PGFS_EIO;
        }
    }
    uint32_t table_crc = crc ^ 0xFFFFFFFFU;

    /* Step 2: Flush table before flipping superblock pointer. */
    if (fs->dev.flush != NULL && fs->dev.flush(fs->dev.ctx) != 0) {
        return -PGFS_EIO;
    }

    /* Step 3: Write alternate superblock slot with incremented generation + CRC32C. */
    pf_zero(pf_scratch(fs), PGBLK_BLOCK_SIZE);
    write_u64_le(pf_scratch(fs), SB_OFF_MAGIC, PGFS_SB_MAGIC);
    write_u32_le(pf_scratch(fs), SB_OFF_VERSION, PGFS_SB_VERSION);
    write_u32_le(pf_scratch(fs), SB_OFF_BLOCK_SIZE, PGBLK_BLOCK_SIZE);
    write_u32_le(pf_scratch(fs), SB_OFF_ALLOC_GRAN, PGFS_BLCKSZ);
    write_u32_le(pf_scratch(fs), SB_OFF_ACTIVE_SLOT, new_slot);
    write_u64_le(pf_scratch(fs), SB_OFF_GENERATION, new_gen);
    write_u64_le(pf_scratch(fs), SB_OFF_TOTAL_BLOCKS, fs->total_blocks);
    write_u64_le(pf_scratch(fs), SB_OFF_TABLE_START_LBA, tstart);
    write_u32_le(pf_scratch(fs), SB_OFF_TABLE_BLOCKS, PGFS_TABLE_BLOCKS);
    write_u32_le(pf_scratch(fs), SB_OFF_MAX_FILES, PGFS_MAX_FILES);
    write_u64_le(pf_scratch(fs), SB_OFF_DATA_START_LBA, fs->data_start_lba);
    write_u64_le(pf_scratch(fs), SB_OFF_NEXT_FILE_ID, fs->next_file_id);
    write_u32_le(pf_scratch(fs), SB_OFF_TABLE_CRC32C, table_crc);
    write_u32_le(pf_scratch(fs), SB_OFF_FILE_COUNT, count_active_files(fs));
    write_u32_le(pf_scratch(fs), SB_OFF_SB_CRC32C, pgfs_crc32c(pf_scratch(fs), SB_OFF_SB_CRC32C));

    if (fs->dev.write_blocks(fs->dev.ctx, sb_slot_lba(new_slot), 1U, pf_scratch(fs)) != 0) {
        return -PGFS_EIO;
    }

    /* Step 4: Flush superblock so the A/B flip is durable. */
    if (fs->dev.flush != NULL && fs->dev.flush(fs->dev.ctx) != 0) {
        return -PGFS_EIO;
    }

    fs->active_slot = new_slot;
    fs->generation = new_gen;
    fs->meta_dirty = false;
    return PGFS_OK;
}

static bool load_and_verify_table(pgfs_t *fs, const parsed_sb_t *sb) {
    uint32_t recs_per_blk = PGBLK_BLOCK_SIZE / PGFS_FILE_REC_DISK_BYTES; /* 8 */
    uint32_t crc = 0xFFFFFFFFU;
    uint32_t active_seen = 0U;

    pf_zero(fs->files, sizeof(fs->files));

    for (uint32_t blk = 0U; blk < PGFS_TABLE_BLOCKS; ++blk) {
        if (fs->dev.read_blocks(fs->dev.ctx, sb->table_start_lba + blk, 1U, pf_scratch(fs)) != 0) {
            return false;
        }
        crc = pgfs_crc32c_update(crc, pf_scratch(fs), PGBLK_BLOCK_SIZE);
        for (uint32_t r = 0U; r < recs_per_blk; ++r) {
            uint32_t idx = blk * recs_per_blk + r;
            if (!decode_file_rec(pf_scratch(fs) + (r * PGFS_FILE_REC_DISK_BYTES),
                                 &fs->files[idx],
                                 sb->data_start_lba,
                                 sb->total_blocks)) {
                return false;
            }
            if ((fs->files[idx].flags & PGFS_REC_IN_USE) != 0U) {
                ++active_seen;
            }
        }
    }

    if ((crc ^ 0xFFFFFFFFU) != sb->table_crc32c) {
        return false;
    }
    if (active_seen != sb->file_count) {
        return false;
    }
    return true;
}

/* --------------------------------------------------------------------------
 * Lookup & validation helpers
 * -------------------------------------------------------------------------- */

static bool validate_dev(const pgblk_dev_t *dev) {
    if (dev == NULL || dev->read_blocks == NULL || dev->write_blocks == NULL) {
        return false;
    }
    if (dev->block_size != PGBLK_BLOCK_SIZE) {
        return false;
    }
    if (dev->total_blocks <= PGFS_DATA_START_LBA + PGFS_BLOCKS_PER_PAGE) {
        return false;
    }
    return true;
}

static int find_rec_by_path(const pgfs_t *fs, const char *norm_path) {
    for (uint32_t i = 0U; i < PGFS_MAX_FILES; ++i) {
        if ((fs->files[i].flags & PGFS_REC_IN_USE) != 0U &&
            pf_strcmp(fs->files[i].path, norm_path) == 0) {
            return (int)i;
        }
    }
    return -1;
}

static int find_free_rec(const pgfs_t *fs) {
    for (uint32_t i = 0U; i < PGFS_MAX_FILES; ++i) {
        if ((fs->files[i].flags & PGFS_REC_IN_USE) == 0U) {
            return (int)i;
        }
    }
    return -1;
}

static bool has_open_fd_for_rec(const pgfs_t *fs, uint32_t rec_idx) {
    for (uint32_t i = 0U; i < PGFS_MAX_FDS; ++i) {
        if (fs->fds[i].in_use && fs->fds[i].rec_idx == rec_idx) {
            return true;
        }
    }
    return false;
}

static bool dir_has_children(const pgfs_t *fs, const char *norm_dir) {
    size_t dlen = pf_strlen(norm_dir);
    for (uint32_t i = 0U; i < PGFS_MAX_FILES; ++i) {
        if ((fs->files[i].flags & PGFS_REC_IN_USE) == 0U) {
            continue;
        }
        const char *p = fs->files[i].path;
        if (pf_strncmp(p, norm_dir, dlen) == 0 && p[dlen] == '/') {
            return true;
        }
    }
    return false;
}

static pgfs_fd_t *get_fd(pgfs_t *fs, int fd) {
    if (fs == NULL || !fs->mounted || fd < 0 || (uint32_t)fd >= PGFS_MAX_FDS) {
        return NULL;
    }
    if (!fs->fds[fd].in_use) {
        return NULL;
    }
    uint32_t idx = fs->fds[fd].rec_idx;
    if (idx >= PGFS_MAX_FILES || (fs->files[idx].flags & PGFS_REC_IN_USE) == 0U ||
        fs->files[idx].file_id != fs->fds[fd].file_id) {
        return NULL;
    }
    return &fs->fds[fd];
}

static int zero_block_range(pgfs_t *fs, uint64_t start_lba, uint32_t block_count) {
    pf_zero(pf_scratch(fs), PGFS_BLCKSZ);
    uint64_t lba = start_lba;
    uint32_t rem = block_count;
    while (rem > 0U) {
        uint32_t chunk = (rem >= PGFS_BLOCKS_PER_PAGE) ? PGFS_BLOCKS_PER_PAGE : 1U;
        if (fs->dev.write_blocks(fs->dev.ctx, lba, chunk, pf_scratch(fs)) != 0) {
            return -PGFS_EIO;
        }
        lba += chunk;
        rem -= chunk;
    }
    return PGFS_OK;
}

/* Ensure file has allocated extents covering `target_size` bytes.
 * Returns 1 if new extents were allocated, 0 if already covered, or <0 error.
 */
static int ensure_extents_for_size(pgfs_t *fs, pgfs_file_rec_t *rec, uint64_t target_size) {
    uint32_t need = required_extents_for_size(rec, target_size);
    if (need > PGFS_MAX_EXTENTS_PER_FILE) {
        return -PGFS_ENOSPC;
    }
    if (need <= rec->extent_count) {
        return 0;
    }

    uint32_t orig_count = rec->extent_count;
    while (rec->extent_count < need) {
        uint32_t blk_cnt = extent_block_count(rec, rec->extent_count);
        uint32_t new_lba = 0U;
        int rc = alloc_contiguous_extent(fs, blk_cnt, &new_lba);
        if (rc != PGFS_OK) {
            /* Roll back newly added extents from this call. */
            while (rec->extent_count > orig_count) {
                --rec->extent_count;
                uint32_t rb_cnt = extent_block_count(rec, rec->extent_count);
                free_range_insert(fs, (uint64_t)rec->extents[rec->extent_count], (uint64_t)rb_cnt);
                rec->extents[rec->extent_count] = 0U;
            }
            return rc;
        }
        rc = zero_block_range(fs, (uint64_t)new_lba, blk_cnt);
        if (rc != PGFS_OK) {
            free_range_insert(fs, (uint64_t)new_lba, (uint64_t)blk_cnt);
            while (rec->extent_count > orig_count) {
                --rec->extent_count;
                uint32_t rb_cnt = extent_block_count(rec, rec->extent_count);
                free_range_insert(fs, (uint64_t)rec->extents[rec->extent_count], (uint64_t)rb_cnt);
                rec->extents[rec->extent_count] = 0U;
            }
            return rc;
        }
        rec->extents[rec->extent_count++] = new_lba;
    }
    return 1;
}

/* --------------------------------------------------------------------------
 * Public API implementation
 * -------------------------------------------------------------------------- */

int pgfs_format(pgfs_t *fs, const pgblk_dev_t *dev) {
    if (fs == NULL || !validate_dev(dev)) {
        return -PGFS_EINVAL;
    }

    pf_zero(fs, sizeof(*fs));
    fs->dev = *dev;
    fs->data_start_lba = PGFS_DATA_START_LBA;
    fs->total_blocks = dev->total_blocks;
    fs->alloc_hint_lba = PGFS_DATA_START_LBA;
    fs->next_file_id = 1ULL;
    fs->active_slot = 1U; /* So first commit writes slot A (0) at generation 1. */
    fs->generation = 0ULL;

    /* Commit slot A (gen 1), then mirror initial empty table into slot B (gen 2)?
     * Better: leave slot A as gen 1 (valid) and commit only slot A so format is fast;
     * first mutation flips atomically to slot B (gen 2) keeping slot A valid!
     */
    int rc = commit_metadata(fs, true);
    if (rc != PGFS_OK) {
        return rc;
    }

    rebuild_free_list(fs);
    fs->mounted = true;
    return PGFS_OK;
}

int pgfs_mount(pgfs_t *fs, const pgblk_dev_t *dev) {
    if (fs == NULL || !validate_dev(dev)) {
        return -PGFS_EINVAL;
    }

    pf_zero(fs, sizeof(*fs));
    fs->dev = *dev;

    parsed_sb_t cands[2];
    bool valid[2] = { false, false };

    for (uint32_t slot = 0U; slot < 2U; ++slot) {
        if (fs->dev.read_blocks(fs->dev.ctx, sb_slot_lba(slot), 1U, pf_scratch(fs)) == 0) {
            valid[slot] = parse_superblock(pf_scratch(fs), slot, dev->total_blocks, &cands[slot]);
        }
    }

    if (!valid[0] && !valid[1]) {
        return -PGFS_ECORRUPT;
    }

    /* Order candidate slots by highest generation first. */
    uint32_t order[2];
    uint32_t ncand = 0U;
    if (valid[0] && valid[1]) {
        if (cands[1].generation >= cands[0].generation) {
            order[0] = 1U;
            order[1] = 0U;
        } else {
            order[0] = 0U;
            order[1] = 1U;
        }
        ncand = 2U;
    } else if (valid[0]) {
        order[0] = 0U;
        ncand = 1U;
        fs->recovered_fallback = true;
    } else {
        order[0] = 1U;
        ncand = 1U;
        fs->recovered_fallback = true;
    }

    for (uint32_t k = 0U; k < ncand; ++k) {
        uint32_t slot = order[k];
        if (load_and_verify_table(fs, &cands[slot])) {
            if (k > 0U) {
                fs->recovered_fallback = true;
            }
            fs->active_slot = cands[slot].active_slot;
            fs->generation = cands[slot].generation;
            fs->total_blocks = cands[slot].total_blocks;
            fs->data_start_lba = cands[slot].data_start_lba;
            fs->next_file_id = cands[slot].next_file_id;
            fs->alloc_hint_lba = fs->data_start_lba;
            rebuild_free_list(fs);
            fs->mounted = true;
            return PGFS_OK;
        }
    }

    pf_zero(fs->files, sizeof(fs->files));
    return -PGFS_ECORRUPT;
}

int pgfs_unmount(pgfs_t *fs) {
    if (fs == NULL || !fs->mounted) {
        return -PGFS_EINVAL;
    }
    int rc = PGFS_OK;
    if (fs->meta_dirty) {
        rc = commit_metadata(fs, false);
    } else if (fs->dev.flush != NULL) {
        if (fs->dev.flush(fs->dev.ctx) != 0) {
            rc = -PGFS_EIO;
        }
    }
    pf_zero(fs->fds, sizeof(fs->fds));
    fs->mounted = false;
    return rc;
}

int pgfs_mkdir(pgfs_t *fs, const char *path) {
    if (fs == NULL || !fs->mounted) {
        return -PGFS_EINVAL;
    }

    char norm[PGFS_MAX_PATH];
    int rc = normalize_path(path, norm, false);
    if (rc != PGFS_OK) {
        return rc;
    }

    if (find_rec_by_path(fs, norm) >= 0) {
        return -PGFS_EEXIST;
    }

    int slot = find_free_rec(fs);
    if (slot < 0) {
        return -PGFS_ENOSPC;
    }

    pgfs_file_rec_t *rec = &fs->files[slot];
    pf_zero(rec, sizeof(*rec));
    rec->file_id = fs->next_file_id++;
    rec->flags = PGFS_REC_IN_USE | PGFS_REC_DIR;
    pf_copy(rec->path, norm, pf_strlen(norm) + 1U);

    fs->meta_dirty = true;
    rc = commit_metadata(fs, true);
    if (rc != PGFS_OK) {
        pf_zero(rec, sizeof(*rec));
        return rc;
    }
    return PGFS_OK;
}

int pgfs_open(pgfs_t *fs, const char *path, int flags) {
    if (fs == NULL || !fs->mounted) {
        return -PGFS_EINVAL;
    }

    char norm[PGFS_MAX_PATH];
    int rc = normalize_path(path, norm, false);
    if (rc != PGFS_OK) {
        return rc;
    }

    int acc = flags & PGFS_O_ACCMODE;
    if (acc != PGFS_O_RDONLY && acc != PGFS_O_WRONLY && acc != PGFS_O_RDWR) {
        return -PGFS_EINVAL;
    }

    int fd = -1;
    for (uint32_t i = 0U; i < PGFS_MAX_FDS; ++i) {
        if (!fs->fds[i].in_use) {
            fd = (int)i;
            break;
        }
    }
    if (fd < 0) {
        return -PGFS_EMFILE;
    }

    int idx = find_rec_by_path(fs, norm);
    bool created = false;
    bool truncated = false;

    if (idx < 0) {
        if ((flags & PGFS_O_CREAT) == 0) {
            return -PGFS_ENOENT;
        }
        idx = find_free_rec(fs);
        if (idx < 0) {
            return -PGFS_ENOSPC;
        }
        pgfs_file_rec_t *rec = &fs->files[idx];
        pf_zero(rec, sizeof(*rec));
        rec->file_id = fs->next_file_id++;
        rec->flags = PGFS_REC_IN_USE;
        classify_path(norm, &rec->file_class, &rec->first_ext_blocks, &rec->stride_blocks);
        pf_copy(rec->path, norm, pf_strlen(norm) + 1U);
        created = true;
    } else {
        if ((flags & PGFS_O_CREAT) != 0 && (flags & PGFS_O_EXCL) != 0) {
            return -PGFS_EEXIST;
        }
        if ((fs->files[idx].flags & PGFS_REC_DIR) != 0U) {
            return -PGFS_EISDIR;
        }
        if ((flags & PGFS_O_TRUNC) != 0) {
            if (acc == PGFS_O_RDONLY) {
                return -PGFS_EACCES;
            }
            pgfs_file_rec_t *rec = &fs->files[idx];
            if (rec->size > 0ULL || rec->extent_count > 0U) {
                rec->size = 0ULL;
                rec->extent_count = 0U;
                pf_zero(rec->extents, sizeof(rec->extents));
                truncated = true;
            }
        }
    }

    if (created || truncated) {
        fs->meta_dirty = true;
        rc = commit_metadata(fs, true);
        if (rc != PGFS_OK) {
            if (created) {
                pf_zero(&fs->files[idx], sizeof(fs->files[idx]));
            }
            return rc;
        }
        if (truncated) {
            rebuild_free_list(fs);
        }
    }

    fs->fds[fd].in_use = true;
    fs->fds[fd].flags = flags;
    fs->fds[fd].rec_idx = (uint32_t)idx;
    fs->fds[fd].file_id = fs->files[idx].file_id;
    return fd;
}

int pgfs_close(pgfs_t *fs, int fd) {
    pgfs_fd_t *h = get_fd(fs, fd);
    if (h == NULL) {
        return -PGFS_EBADF;
    }
    pf_zero(h, sizeof(*h));
    return PGFS_OK;
}

int64_t pgfs_pread(pgfs_t *fs, int fd, void *buf, size_t count, uint64_t offset) {
    pgfs_fd_t *h = get_fd(fs, fd);
    if (h == NULL) {
        return -PGFS_EBADF;
    }
    if ((h->flags & PGFS_O_ACCMODE) == PGFS_O_WRONLY) {
        return -PGFS_EACCES;
    }
    if (buf == NULL && count > 0U) {
        return -PGFS_EINVAL;
    }
    if (count == 0U) {
        return 0;
    }

    const pgfs_file_rec_t *rec = &fs->files[h->rec_idx];
    if (offset >= rec->size) {
        return 0;
    }

    uint64_t avail = rec->size - offset;
    size_t to_read = (count < avail) ? count : (size_t)avail;
    uint8_t *dst = (uint8_t *)buf;
    size_t done = 0U;

    /* Fast path: direct zero-copy DMA for 8 KiB-aligned page reads into
     * 4 KiB-aligned caller buffers (PostgreSQL shared_buffers path).
     */
    while (done < to_read) {
        uint64_t cur_off = offset + done;
        size_t rem = to_read - done;
        uint64_t lba = 0ULL;
        uint32_t contig = 0U;

        int rc = map_offset_to_lba(rec, cur_off, &lba, &contig);
        if (rc != PGFS_OK) {
            return done > 0U ? (int64_t)done : (int64_t)rc;
        }

        uint8_t *cur_dst = dst + done;
        bool off_aligned = ((cur_off % PGFS_BLCKSZ) == 0ULL);
        bool len_aligned = (rem >= PGFS_BLCKSZ);
        bool buf_aligned = (((uintptr_t)cur_dst % PGBLK_BLOCK_SIZE) == 0U);

        if (off_aligned && len_aligned && buf_aligned) {
            uint32_t want_blocks = (uint32_t)(rem / PGBLK_BLOCK_SIZE);
            /* Keep DMA chunks 8 KiB-aligned (even block count). */
            want_blocks &= ~(PGFS_BLOCKS_PER_PAGE - 1U);
            if (want_blocks > contig) {
                want_blocks = contig;
            }
            if (fs->dev.read_blocks(fs->dev.ctx, lba, want_blocks, cur_dst) != 0) {
                return done > 0U ? (int64_t)done : -PGFS_EIO;
            }
            done += (size_t)want_blocks * PGBLK_BLOCK_SIZE;
            continue;
        }

        /* Slow path: unaligned / small control-file I/O via the single 8 KiB
         * scratch buffer (reads up to 1 or 2 blocks at a time).
         */
        size_t off_in_blk = (size_t)(cur_off % PGBLK_BLOCK_SIZE);
        uint32_t take_blks = (contig >= PGFS_BLOCKS_PER_PAGE && (off_in_blk + rem) > PGBLK_BLOCK_SIZE)
                             ? PGFS_BLOCKS_PER_PAGE : 1U;
        if (fs->dev.read_blocks(fs->dev.ctx, lba, take_blks, pf_scratch(fs)) != 0) {
            return done > 0U ? (int64_t)done : -PGFS_EIO;
        }
        size_t chunk = (size_t)take_blks * PGBLK_BLOCK_SIZE - off_in_blk;
        if (chunk > rem) {
            chunk = rem;
        }
        pf_copy(cur_dst, pf_scratch(fs) + off_in_blk, chunk);
        done += chunk;
    }

    return (int64_t)done;
}

int64_t pgfs_pwrite(pgfs_t *fs, int fd, const void *buf, size_t count, uint64_t offset) {
    pgfs_fd_t *h = get_fd(fs, fd);
    if (h == NULL) {
        return -PGFS_EBADF;
    }
    if ((h->flags & PGFS_O_ACCMODE) == PGFS_O_RDONLY) {
        return -PGFS_EACCES;
    }
    if (buf == NULL && count > 0U) {
        return -PGFS_EINVAL;
    }
    if (count == 0U) {
        return 0;
    }

    if (offset > UINT64_MAX - (uint64_t)count) {
        return -PGFS_EINVAL;
    }

    pgfs_file_rec_t *rec = &fs->files[h->rec_idx];
    uint64_t end_off = offset + (uint64_t)count;
    bool grew_size = (end_off > rec->size);

    /* Ensure backing coarse extents cover [0, end_off). Steady-state overwrites
     * inside allocated extents do NOT allocate and do NOT touch metadata!
     */
    int ext_rc = ensure_extents_for_size(fs, rec, end_off);
    if (ext_rc < 0) {
        return (int64_t)ext_rc;
    }
    bool allocated = (ext_rc > 0);

    const uint8_t *src = (const uint8_t *)buf;
    size_t done = 0U;

    while (done < count) {
        uint64_t cur_off = offset + done;
        size_t rem = count - done;
        uint64_t lba = 0ULL;
        uint32_t contig = 0U;

        int rc = map_offset_to_lba(rec, cur_off, &lba, &contig);
        if (rc != PGFS_OK) {
            return done > 0U ? (int64_t)done : (int64_t)rc;
        }

        const uint8_t *cur_src = src + done;
        bool off_aligned = ((cur_off % PGFS_BLCKSZ) == 0ULL);
        bool len_aligned = (rem >= PGFS_BLCKSZ);
        bool buf_aligned = (((uintptr_t)cur_src % PGBLK_BLOCK_SIZE) == 0U);

        if (off_aligned && len_aligned && buf_aligned) {
            /* Direct zero-copy DMA write — zero scratch copy, zero metadata write. */
            uint32_t want_blocks = (uint32_t)(rem / PGBLK_BLOCK_SIZE);
            want_blocks &= ~(PGFS_BLOCKS_PER_PAGE - 1U);
            if (want_blocks > contig) {
                want_blocks = contig;
            }
            if (fs->dev.write_blocks(fs->dev.ctx, lba, want_blocks, cur_src) != 0) {
                return done > 0U ? (int64_t)done : -PGFS_EIO;
            }
            done += (size_t)want_blocks * PGBLK_BLOCK_SIZE;
            continue;
        }

        /* Slow path: unaligned / small control-file RMW through the single 8 KiB
         * scratch buffer.
         */
        size_t off_in_blk = (size_t)(cur_off % PGBLK_BLOCK_SIZE);
        uint32_t take_blks = (contig >= PGFS_BLOCKS_PER_PAGE &&
                              (off_in_blk == 0U) && (rem >= PGFS_BLCKSZ))
                             ? PGFS_BLOCKS_PER_PAGE : 1U;
        size_t span = (size_t)take_blks * PGBLK_BLOCK_SIZE;
        size_t chunk = span - off_in_blk;
        if (chunk > rem) {
            chunk = rem;
        }

        if (off_in_blk != 0U || chunk < span) {
            if (fs->dev.read_blocks(fs->dev.ctx, lba, take_blks, pf_scratch(fs)) != 0) {
                return done > 0U ? (int64_t)done : -PGFS_EIO;
            }
        }
        pf_copy(pf_scratch(fs) + off_in_blk, cur_src, chunk);
        if (fs->dev.write_blocks(fs->dev.ctx, lba, take_blks, pf_scratch(fs)) != 0) {
            return done > 0U ? (int64_t)done : -PGFS_EIO;
        }
        done += chunk;
    }

    if (grew_size || allocated) {
        if (grew_size) {
            rec->size = end_off;
        }
        fs->meta_dirty = true;
        int rc = commit_metadata(fs, true);
        if (rc != PGFS_OK) {
            return (int64_t)rc;
        }
    }

    return (int64_t)done;
}

int pgfs_fstat(pgfs_t *fs, int fd, pgfs_stat_t *st) {
    pgfs_fd_t *h = get_fd(fs, fd);
    if (h == NULL) {
        return -PGFS_EBADF;
    }
    if (st == NULL) {
        return -PGFS_EINVAL;
    }

    const pgfs_file_rec_t *rec = &fs->files[h->rec_idx];
    pf_zero(st, sizeof(*st));
    st->file_id = rec->file_id;
    st->size = rec->size;
    st->allocated_bytes = total_allocated_blocks(rec) * PGBLK_BLOCK_SIZE;
    st->flags = rec->flags;
    st->file_class = rec->file_class;
    st->extent_count = rec->extent_count;
    st->is_dir = ((rec->flags & PGFS_REC_DIR) != 0U);
    return PGFS_OK;
}

int pgfs_stat(pgfs_t *fs, const char *path, pgfs_stat_t *st) {
    if (fs == NULL || !fs->mounted || st == NULL) {
        return -PGFS_EINVAL;
    }

    char norm[PGFS_MAX_PATH];
    int rc = normalize_path(path, norm, true);
    if (rc != PGFS_OK) {
        return rc;
    }

    if (norm[0] == '\0') {
        pf_zero(st, sizeof(*st));
        st->is_dir = true;
        st->flags = PGFS_REC_IN_USE | PGFS_REC_DIR;
        return PGFS_OK;
    }

    int idx = find_rec_by_path(fs, norm);
    if (idx < 0) {
        return -PGFS_ENOENT;
    }

    const pgfs_file_rec_t *rec = &fs->files[idx];
    pf_zero(st, sizeof(*st));
    st->file_id = rec->file_id;
    st->size = rec->size;
    st->allocated_bytes = total_allocated_blocks(rec) * PGBLK_BLOCK_SIZE;
    st->flags = rec->flags;
    st->file_class = rec->file_class;
    st->extent_count = rec->extent_count;
    st->is_dir = ((rec->flags & PGFS_REC_DIR) != 0U);
    return PGFS_OK;
}

int pgfs_ftruncate(pgfs_t *fs, int fd, uint64_t length) {
    pgfs_fd_t *h = get_fd(fs, fd);
    if (h == NULL) {
        return -PGFS_EBADF;
    }
    if ((h->flags & PGFS_O_ACCMODE) == PGFS_O_RDONLY) {
        return -PGFS_EACCES;
    }

    pgfs_file_rec_t *rec = &fs->files[h->rec_idx];
    if (length == rec->size) {
        return PGFS_OK;
    }

    if (length > rec->size) {
        int rc = ensure_extents_for_size(fs, rec, length);
        if (rc < 0) {
            return rc;
        }
        rec->size = length;
        fs->meta_dirty = true;
        return commit_metadata(fs, true);
    }

    /* Shrinking: zero tail of the last retained block (if partial), drop
     * trailing extents, and commit atomically before rebuilding free list.
     */
    uint32_t keep_exts = required_extents_for_size(rec, length);
    size_t tail_off = (size_t)(length % PGBLK_BLOCK_SIZE);
    if (tail_off != 0U) {
        uint64_t lba = 0ULL;
        uint32_t contig = 0U;
        if (map_offset_to_lba(rec, length, &lba, &contig) == PGFS_OK) {
            if (fs->dev.read_blocks(fs->dev.ctx, lba, 1U, pf_scratch(fs)) != 0) {
                return -PGFS_EIO;
            }
            pf_zero(pf_scratch(fs) + tail_off, PGBLK_BLOCK_SIZE - tail_off);
            if (fs->dev.write_blocks(fs->dev.ctx, lba, 1U, pf_scratch(fs)) != 0) {
                return -PGFS_EIO;
            }
        }
    }

    uint32_t old_count = rec->extent_count;
    rec->size = length;
    rec->extent_count = keep_exts;
    for (uint32_t e = keep_exts; e < old_count; ++e) {
        rec->extents[e] = 0U;
    }

    fs->meta_dirty = true;
    int rc = commit_metadata(fs, true);
    if (rc != PGFS_OK) {
        return rc;
    }
    rebuild_free_list(fs);
    return PGFS_OK;
}

int pgfs_fsync(pgfs_t *fs, int fd) {
    if (fd >= 0 && get_fd(fs, fd) == NULL) {
        return -PGFS_EBADF;
    }
    if (fs == NULL || !fs->mounted) {
        return -PGFS_EINVAL;
    }
    if (fs->meta_dirty) {
        return commit_metadata(fs, false);
    }
    if (fs->dev.flush != NULL && fs->dev.flush(fs->dev.ctx) != 0) {
        return -PGFS_EIO;
    }
    return PGFS_OK;
}

int pgfs_rename(pgfs_t *fs, const char *oldpath, const char *newpath) {
    if (fs == NULL || !fs->mounted) {
        return -PGFS_EINVAL;
    }

    char old_norm[PGFS_MAX_PATH];
    char new_norm[PGFS_MAX_PATH];
    int rc = normalize_path(oldpath, old_norm, false);
    if (rc != PGFS_OK) {
        return rc;
    }
    rc = normalize_path(newpath, new_norm, false);
    if (rc != PGFS_OK) {
        return rc;
    }

    int old_idx = find_rec_by_path(fs, old_norm);
    if (old_idx < 0) {
        return -PGFS_ENOENT;
    }
    if (pf_strcmp(old_norm, new_norm) == 0) {
        return PGFS_OK;
    }

    int dst_idx = find_rec_by_path(fs, new_norm);
    bool src_is_dir = ((fs->files[old_idx].flags & PGFS_REC_DIR) != 0U);
    if (dst_idx >= 0) {
        bool dst_is_dir = ((fs->files[dst_idx].flags & PGFS_REC_DIR) != 0U);
        if (src_is_dir && !dst_is_dir) {
            return -PGFS_ENOTDIR;
        }
        if (!src_is_dir && dst_is_dir) {
            return -PGFS_EISDIR;
        }
        if (dst_is_dir && dir_has_children(fs, new_norm)) {
            return -PGFS_ENOTEMPTY;
        }
        if (has_open_fd_for_rec(fs, (uint32_t)dst_idx)) {
            return -PGFS_EBUSY;
        }
    }

    /* Update in-memory table, flip A/B slot atomically, then reclaim replaced
     * target extents strictly AFTER the new superblock is durable.
     */
    pgfs_file_rec_t saved_dst;
    bool had_dst = (dst_idx >= 0);
    if (had_dst) {
        saved_dst = fs->files[dst_idx];
        pf_zero(&fs->files[dst_idx], sizeof(fs->files[dst_idx]));
    }

    char saved_path[PGFS_MAX_PATH];
    pf_copy(saved_path, fs->files[old_idx].path, PGFS_MAX_PATH);
    pf_copy(fs->files[old_idx].path, new_norm, pf_strlen(new_norm) + 1U);

    fs->meta_dirty = true;
    rc = commit_metadata(fs, true);
    if (rc != PGFS_OK) {
        pf_copy(fs->files[old_idx].path, saved_path, PGFS_MAX_PATH);
        if (had_dst) {
            fs->files[dst_idx] = saved_dst;
        }
        return rc;
    }

    if (had_dst) {
        rebuild_free_list(fs);
    }
    return PGFS_OK;
}

int pgfs_unlink(pgfs_t *fs, const char *path) {
    if (fs == NULL || !fs->mounted) {
        return -PGFS_EINVAL;
    }

    char norm[PGFS_MAX_PATH];
    int rc = normalize_path(path, norm, false);
    if (rc != PGFS_OK) {
        return rc;
    }

    int idx = find_rec_by_path(fs, norm);
    if (idx < 0) {
        return -PGFS_ENOENT;
    }

    if ((fs->files[idx].flags & PGFS_REC_DIR) != 0U) {
        if (dir_has_children(fs, norm)) {
            return -PGFS_ENOTEMPTY;
        }
    } else if (has_open_fd_for_rec(fs, (uint32_t)idx)) {
        return -PGFS_EBUSY;
    }

    pgfs_file_rec_t saved = fs->files[idx];
    pf_zero(&fs->files[idx], sizeof(fs->files[idx]));

    fs->meta_dirty = true;
    rc = commit_metadata(fs, true);
    if (rc != PGFS_OK) {
        fs->files[idx] = saved;
        return rc;
    }

    if ((saved.flags & PGFS_REC_DIR) == 0U && saved.extent_count > 0U) {
        rebuild_free_list(fs);
    }
    return PGFS_OK;
}

int pgfs_readdir(pgfs_t *fs, const char *dir_path,
                 pgfs_dirent_t *out, size_t max_entries, size_t *out_count) {
    if (fs == NULL || !fs->mounted || out_count == NULL) {
        return -PGFS_EINVAL;
    }
    if (max_entries > 0U && out == NULL) {
        return -PGFS_EINVAL;
    }

    char norm[PGFS_MAX_PATH];
    int rc = normalize_path(dir_path == NULL ? "" : dir_path, norm, true);
    if (rc != PGFS_OK) {
        return rc;
    }

    size_t dlen = pf_strlen(norm);
    size_t written = 0U;

    for (uint32_t i = 0U; i < PGFS_MAX_FILES; ++i) {
        const pgfs_file_rec_t *rec = &fs->files[i];
        if ((rec->flags & PGFS_REC_IN_USE) == 0U) {
            continue;
        }

        const char *rest = NULL;
        if (dlen == 0U) {
            rest = rec->path;
        } else if (pf_strncmp(rec->path, norm, dlen) == 0 && rec->path[dlen] == '/') {
            rest = rec->path + dlen + 1U;
        } else {
            continue;
        }

        /* Extract immediate child component. */
        size_t clen = 0U;
        bool implicit_dir = false;
        while (rest[clen] != '\0' && rest[clen] != '/') {
            ++clen;
        }
        if (clen == 0U) {
            continue;
        }
        if (rest[clen] == '/') {
            implicit_dir = true;
        }

        char name[PGFS_MAX_PATH];
        pf_copy(name, rest, clen);
        name[clen] = '\0';

        /* Deduplicate if an implicit directory prefix appears multiple times. */
        bool dup = false;
        for (size_t k = 0U; k < written; ++k) {
            if (pf_strcmp(out[k].name, name) == 0) {
                /* Upgrade implicit dir metadata if we hit the explicit dir record. */
                if (!implicit_dir) {
                    out[k].file_id = rec->file_id;
                    out[k].size = rec->size;
                    out[k].is_dir = ((rec->flags & PGFS_REC_DIR) != 0U);
                }
                dup = true;
                break;
            }
        }
        if (dup) {
            continue;
        }

        if (written < max_entries) {
            pf_zero(&out[written], sizeof(out[written]));
            pf_copy(out[written].name, name, clen + 1U);
            if (implicit_dir) {
                out[written].is_dir = true;
                out[written].file_id = 0ULL;
                out[written].size = 0ULL;
            } else {
                out[written].file_id = rec->file_id;
                out[written].size = rec->size;
                out[written].is_dir = ((rec->flags & PGFS_REC_DIR) != 0U);
            }
            ++written;
        }
    }

    *out_count = written;
    return PGFS_OK;
}

/* --------------------------------------------------------------------------
 * Inspection helpers
 * -------------------------------------------------------------------------- */

uint64_t pgfs_generation(const pgfs_t *fs) {
    return (fs != NULL && fs->mounted) ? fs->generation : 0ULL;
}

uint32_t pgfs_active_slot(const pgfs_t *fs) {
    return (fs != NULL && fs->mounted) ? fs->active_slot : 0U;
}

bool pgfs_did_recover_fallback(const pgfs_t *fs) {
    return (fs != NULL) ? fs->recovered_fallback : false;
}

int pgfs_file_extents(const pgfs_t *fs, const char *path, pgfs_extent_info_t *out) {
    if (fs == NULL || !fs->mounted || out == NULL) {
        return -PGFS_EINVAL;
    }

    char norm[PGFS_MAX_PATH];
    int rc = normalize_path(path, norm, false);
    if (rc != PGFS_OK) {
        return rc;
    }

    int idx = find_rec_by_path(fs, norm);
    if (idx < 0) {
        return -PGFS_ENOENT;
    }

    const pgfs_file_rec_t *rec = &fs->files[idx];
    pf_zero(out, sizeof(*out));
    out->extent_count = rec->extent_count;
    out->first_ext_blocks = rec->first_ext_blocks;
    out->stride_blocks = rec->stride_blocks;
    out->first_lba = rec->extent_count > 0U ? (uint64_t)rec->extents[0] : 0ULL;
    out->allocated_blocks = total_allocated_blocks(rec);
    return PGFS_OK;
}
