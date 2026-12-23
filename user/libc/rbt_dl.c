/* Freestanding, strict-W^X ELF64 (ET_DYN / EM_X86_64) dynamic loader. */
#include "rbt_dl.h"

/* ELF64 constants (x86-64 System V ABI). */
#define DL_EI_NIDENT         16U
#define DL_EI_CLASS          4U
#define DL_EI_DATA           5U
#define DL_EI_VERSION        6U
#define DL_ELFCLASS64        2U
#define DL_ELFDATA2LSB       1U
#define DL_EV_CURRENT        1U
#define DL_ET_DYN            3U
#define DL_EM_X86_64         62U

#define DL_PT_LOAD           1U
#define DL_PT_DYNAMIC        2U
#define DL_PT_PHDR           6U
#define DL_PT_TLS            7U

#define DL_PF_X              1U
#define DL_PF_W              2U
#define DL_PF_R              4U

#define DL_DT_NULL           0LL
#define DL_DT_NEEDED         1LL
#define DL_DT_PLTRELSZ       2LL
#define DL_DT_HASH           4LL
#define DL_DT_STRTAB         5LL
#define DL_DT_SYMTAB         6LL
#define DL_DT_RELA           7LL
#define DL_DT_RELASZ         8LL
#define DL_DT_RELAENT        9LL
#define DL_DT_STRSZ          10LL
#define DL_DT_SYMENT         11LL
#define DL_DT_INIT           12LL
#define DL_DT_FINI           13LL
#define DL_DT_SONAME         14LL
#define DL_DT_PLTREL         20LL
#define DL_DT_JMPREL         23LL
#define DL_DT_INIT_ARRAY     25LL
#define DL_DT_FINI_ARRAY     26LL
#define DL_DT_INIT_ARRAYSZ   27LL
#define DL_DT_FINI_ARRAYSZ   28LL
#define DL_DT_GNU_HASH       0x6ffffef5LL

#define DL_SHN_UNDEF         0U
#define DL_SHN_ABS           0xfff1U
#define DL_SHN_COMMON        0xfff2U

#define DL_STB_LOCAL         0U
#define DL_STB_GLOBAL        1U
#define DL_STB_WEAK          2U

#define DL_R_X86_64_NONE      0U
#define DL_R_X86_64_64        1U
#define DL_R_X86_64_GLOB_DAT  6U
#define DL_R_X86_64_JUMP_SLOT 7U
#define DL_R_X86_64_RELATIVE  8U
#define DL_R_X86_64_DTPMOD64  16U
#define DL_R_X86_64_DTPOFF64  17U

#define DL_EHDR_SIZE         64U
#define DL_PHDR_SIZE         56U
#define DL_DYN_SIZE          16U
#define DL_SYM_SIZE          24U
#define DL_RELA_SIZE         24U
#define DL_IO_CHUNK          1024U

#define DL_ELF64_ST_BIND(i)  ((uint8_t)((i) >> 4U))
#define DL_ELF64_R_SYM(i)    ((uint32_t)((i) >> 32U))
#define DL_ELF64_R_TYPE(i)   ((uint32_t)((i) & 0xffffffffULL))

typedef struct dl_ehdr {
    uint8_t  e_ident[DL_EI_NIDENT];
    uint16_t e_type;
    uint16_t e_machine;
    uint32_t e_version;
    uint64_t e_entry;
    uint64_t e_phoff;
    uint64_t e_shoff;
    uint32_t e_flags;
    uint16_t e_ehsize;
    uint16_t e_phentsize;
    uint16_t e_phnum;
    uint16_t e_shentsize;
    uint16_t e_shnum;
    uint16_t e_shstrndx;
} dl_ehdr_t;

typedef struct dl_phdr {
    uint32_t p_type;
    uint32_t p_flags;
    uint64_t p_offset;
    uint64_t p_vaddr;
    uint64_t p_paddr;
    uint64_t p_filesz;
    uint64_t p_memsz;
    uint64_t p_align;
} dl_phdr_t;

typedef struct dl_dyn {
    int64_t  d_tag;
    uint64_t d_val;
} dl_dyn_t;

typedef struct dl_sym {
    uint32_t st_name;
    uint8_t  st_info;
    uint8_t  st_other;
    uint16_t st_shndx;
    uint64_t st_value;
    uint64_t st_size;
} dl_sym_t;

typedef struct dl_rela {
    uint64_t r_offset;
    uint64_t r_info;
    int64_t  r_addend;
} dl_rela_t;

/* --- Freestanding byte/string/math helpers --- */

static void dl_memset(void *dst, uint8_t val, size_t n) {
    uint8_t *p = (uint8_t *)dst;
    for (size_t i = 0U; i < n; i++) {
        p[i] = val;
    }
}

static void dl_memcpy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0U; i < n; i++) {
        d[i] = s[i];
    }
}

static size_t dl_strlen(const char *s) {
    size_t n = 0U;
    while (s[n] != '\0') {
        n++;
    }
    return n;
}

static bool dl_streq(const char *a, const char *b) {
    size_t i = 0U;
    while (a[i] != '\0' && b[i] != '\0') {
        if (a[i] != b[i]) {
            return false;
        }
        i++;
    }
    return a[i] == b[i];
}

static void dl_err_clear(rbt_dl_ctx_t *ctx) {
    ctx->has_error = false;
    ctx->last_error[0] = '\0';
}

static void dl_err_append(char *buf, size_t cap, size_t *pos, const char *s) {
    if (s == NULL) {
        return;
    }
    while (*s != '\0' && *pos + 1U < cap) {
        buf[*pos] = *s;
        (*pos)++;
        s++;
    }
    buf[*pos] = '\0';
}

static void dl_set_err(rbt_dl_ctx_t *ctx, const char *msg) {
    size_t pos = 0U;
    ctx->last_error[0] = '\0';
    dl_err_append(ctx->last_error, sizeof(ctx->last_error), &pos, msg);
    ctx->has_error = true;
}

static void dl_set_err2(rbt_dl_ctx_t *ctx, const char *prefix, const char *detail) {
    size_t pos = 0U;
    ctx->last_error[0] = '\0';
    dl_err_append(ctx->last_error, sizeof(ctx->last_error), &pos, prefix);
    dl_err_append(ctx->last_error, sizeof(ctx->last_error), &pos, detail);
    ctx->has_error = true;
}

static bool dl_add_u64(uint64_t a, uint64_t b, uint64_t *out) {
    if (a > UINT64_MAX - b) {
        return false;
    }
    *out = a + b;
    return true;
}

static bool dl_mul_u64(uint64_t a, uint64_t b, uint64_t *out) {
    if (a != 0U && b > UINT64_MAX / a) {
        return false;
    }
    *out = a * b;
    return true;
}

static bool dl_align_up_page(uint64_t v, uint64_t *out) {
    const uint64_t mask = (uint64_t)RBT_DL_PAGE_SIZE - 1ULL;
    if (v > UINT64_MAX - mask) {
        return false;
    }
    *out = (v + mask) & ~mask;
    return true;
}

static uint16_t dl_get_u16(const uint8_t *p) {
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8U));
}

static uint32_t dl_get_u32(const uint8_t *p) {
    return ((uint32_t)p[0]) |
           ((uint32_t)p[1] << 8U) |
           ((uint32_t)p[2] << 16U) |
           ((uint32_t)p[3] << 24U);
}

static uint64_t dl_get_u64(const uint8_t *p) {
    return ((uint64_t)dl_get_u32(p)) |
           ((uint64_t)dl_get_u32(p + 4U) << 32U);
}

static void dl_put_u64(uint8_t *p, uint64_t v) {
    p[0] = (uint8_t)(v & 0xffU);
    p[1] = (uint8_t)((v >> 8U) & 0xffU);
    p[2] = (uint8_t)((v >> 16U) & 0xffU);
    p[3] = (uint8_t)((v >> 24U) & 0xffU);
    p[4] = (uint8_t)((v >> 32U) & 0xffU);
    p[5] = (uint8_t)((v >> 40U) & 0xffU);
    p[6] = (uint8_t)((v >> 48U) & 0xffU);
    p[7] = (uint8_t)((v >> 56U) & 0xffU);
}

static void dl_decode_ehdr(const uint8_t *buf, dl_ehdr_t *out) {
    dl_memcpy(out->e_ident, buf, DL_EI_NIDENT);
    out->e_type      = dl_get_u16(buf + 16U);
    out->e_machine   = dl_get_u16(buf + 18U);
    out->e_version   = dl_get_u32(buf + 20U);
    out->e_entry     = dl_get_u64(buf + 24U);
    out->e_phoff     = dl_get_u64(buf + 32U);
    out->e_shoff     = dl_get_u64(buf + 40U);
    out->e_flags     = dl_get_u32(buf + 48U);
    out->e_ehsize    = dl_get_u16(buf + 52U);
    out->e_phentsize = dl_get_u16(buf + 54U);
    out->e_phnum     = dl_get_u16(buf + 56U);
    out->e_shentsize = dl_get_u16(buf + 58U);
    out->e_shnum     = dl_get_u16(buf + 60U);
    out->e_shstrndx  = dl_get_u16(buf + 62U);
}

static void dl_decode_phdr(const uint8_t *buf, dl_phdr_t *out) {
    out->p_type   = dl_get_u32(buf + 0U);
    out->p_flags  = dl_get_u32(buf + 4U);
    out->p_offset = dl_get_u64(buf + 8U);
    out->p_vaddr  = dl_get_u64(buf + 16U);
    out->p_paddr  = dl_get_u64(buf + 24U);
    out->p_filesz = dl_get_u64(buf + 32U);
    out->p_memsz  = dl_get_u64(buf + 40U);
    out->p_align  = dl_get_u64(buf + 48U);
}

static void dl_decode_dyn(const uint8_t *buf, dl_dyn_t *out) {
    out->d_tag = (int64_t)dl_get_u64(buf + 0U);
    out->d_val = dl_get_u64(buf + 8U);
}

static void dl_decode_sym(const uint8_t *buf, dl_sym_t *out) {
    out->st_name  = dl_get_u32(buf + 0U);
    out->st_info  = buf[4U];
    out->st_other = buf[5U];
    out->st_shndx = dl_get_u16(buf + 6U);
    out->st_value = dl_get_u64(buf + 8U);
    out->st_size  = dl_get_u64(buf + 16U);
}

static void dl_decode_rela(const uint8_t *buf, dl_rela_t *out) {
    out->r_offset = dl_get_u64(buf + 0U);
    out->r_info   = dl_get_u64(buf + 8U);
    out->r_addend = (int64_t)dl_get_u64(buf + 16U);
}

static uint32_t dl_sysv_hash(const char *s) {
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

static uint32_t dl_gnu_hash(const char *s) {
    uint32_t h = 5381U;
    for (const unsigned char *p = (const unsigned char *)s; *p != 0U; p++) {
        h = (h << 5U) + h + (uint32_t)(*p);
    }
    return h;
}

/* --- Segment memory helpers --- */

static int dl_write_data_seg(const rbt_dl_ctx_t *ctx, const rbt_dl_seg_t *seg,
                             uint64_t seg_off, const void *src, size_t len) {
    if (len == 0U) {
        return RBT_DL_OK;
    }
    uint64_t seg_bytes = seg->page_count * (uint64_t)RBT_DL_PAGE_SIZE;
    if (seg_off > seg_bytes || (uint64_t)len > seg_bytes - seg_off) {
        return RBT_DL_ERR_INVAL;
    }
    if (ctx->ops.write_data != NULL) {
        return ctx->ops.write_data(ctx->ops.ctx, seg->mapped_va, seg_off, src, len);
    }
    dl_memcpy((uint8_t *)(uintptr_t)(seg->mapped_va + seg_off), src, len);
    return RBT_DL_OK;
}

static int dl_read_data_seg(const rbt_dl_ctx_t *ctx, const rbt_dl_seg_t *seg,
                            uint64_t seg_off, void *dst, size_t len) {
    if (len == 0U) {
        return RBT_DL_OK;
    }
    uint64_t seg_bytes = seg->page_count * (uint64_t)RBT_DL_PAGE_SIZE;
    if (seg_off > seg_bytes || (uint64_t)len > seg_bytes - seg_off) {
        return RBT_DL_ERR_INVAL;
    }
    if (ctx->ops.read_data != NULL) {
        return ctx->ops.read_data(ctx->ops.ctx, seg->mapped_va, seg_off, dst, len);
    }
    dl_memcpy(dst, (const uint8_t *)(uintptr_t)(seg->mapped_va + seg_off), len);
    return RBT_DL_OK;
}

static int dl_read_code_seg(const rbt_dl_ctx_t *ctx, const rbt_dl_seg_t *seg,
                            uint64_t seg_off, void *dst, size_t len) {
    if (len == 0U) {
        return RBT_DL_OK;
    }
    uint64_t seg_bytes = seg->page_count * (uint64_t)RBT_DL_PAGE_SIZE;
    if (seg_off > seg_bytes || (uint64_t)len > seg_bytes - seg_off) {
        return RBT_DL_ERR_INVAL;
    }
    if (ctx->ops.read_code != NULL) {
        return ctx->ops.read_code(ctx->ops.ctx, seg->region_id, seg_off, dst, len);
    }
    dl_memcpy(dst, (const uint8_t *)(uintptr_t)(seg->mapped_va + seg_off), len);
    return RBT_DL_OK;
}

static bool dl_seg_uses_dual(const rbt_dl_seg_t *seg) {
    /* Strictly reserve DualCodeWx -> CodeRx for executable (PF_X) segments.
     * Pure PF_R segments stay non-executable (NX) via alloc_data + protect_ro. */
    return seg->is_code;
}

static int dl_zero_seg_range(const rbt_dl_ctx_t *ctx, const rbt_dl_seg_t *seg,
                             uint64_t seg_off, uint64_t len) {
    uint8_t zeros[DL_IO_CHUNK];
    dl_memset(zeros, 0U, sizeof(zeros));
    uint64_t done = 0U;
    while (done < len) {
        uint64_t rem = len - done;
        size_t chunk = (rem > (uint64_t)sizeof(zeros)) ? sizeof(zeros) : (size_t)rem;
        int rc = RBT_DL_OK;
        if (dl_seg_uses_dual(seg)) {
            if (seg->sealed) {
                return RBT_DL_ERR_ACCES;
            }
            rc = ctx->ops.write_dual_code(ctx->ops.ctx, seg->region_id,
                                          seg_off + done, zeros, chunk);
        } else {
            rc = dl_write_data_seg(ctx, seg, seg_off + done, zeros, chunk);
        }
        if (rc != 0) {
            return rc;
        }
        done += (uint64_t)chunk;
    }
    return RBT_DL_OK;
}

/* Locate loaded segment covering [vaddr, vaddr + access_len). */
static const rbt_dl_seg_t *dl_find_seg_const(const rbt_dl_mod_t *mod,
                                             uint64_t vaddr,
                                             uint64_t access_len,
                                             uint64_t *out_seg_off) {
    for (uint32_t i = 0U; i < mod->seg_count; i++) {
        const rbt_dl_seg_t *seg = &mod->segs[i];
        if (!seg->allocated) {
            continue;
        }
        if (vaddr < seg->p_vaddr) {
            continue;
        }
        uint64_t rel = vaddr - seg->p_vaddr;
        if (access_len == 0U) {
            if (rel < seg->p_memsz) {
                if (out_seg_off != NULL) {
                    *out_seg_off = (vaddr - seg->vaddr_start);
                }
                return seg;
            }
        } else {
            if (rel < seg->p_memsz && access_len <= seg->p_memsz - rel) {
                if (out_seg_off != NULL) {
                    *out_seg_off = (vaddr - seg->vaddr_start);
                }
                return seg;
            }
        }
    }
    return NULL;
}

static rbt_dl_seg_t *dl_find_seg_mut(rbt_dl_mod_t *mod,
                                     uint64_t vaddr,
                                     uint64_t access_len,
                                     uint64_t *out_seg_off) {
    const rbt_dl_seg_t *s = dl_find_seg_const(mod, vaddr, access_len, out_seg_off);
    if (s == NULL) {
        return NULL;
    }
    return &mod->segs[s - mod->segs];
}

static bool dl_vaddr_to_mapped(const rbt_dl_mod_t *mod,
                               uint64_t vaddr,
                               uint64_t access_len,
                               uint64_t *out_va) {
    uint64_t seg_off = 0U;
    const rbt_dl_seg_t *seg = dl_find_seg_const(mod, vaddr, access_len, &seg_off);
    if (seg == NULL) {
        return false;
    }
    return dl_add_u64(seg->mapped_va, seg_off, out_va);
}

static int dl_read_vaddr(const rbt_dl_ctx_t *ctx, const rbt_dl_mod_t *mod,
                         uint64_t vaddr, void *dst, size_t len) {
    uint64_t seg_off = 0U;
    const rbt_dl_seg_t *seg = dl_find_seg_const(mod, vaddr, (uint64_t)len, &seg_off);
    if (seg == NULL) {
        return RBT_DL_ERR_FORMAT;
    }
    if (dl_seg_uses_dual(seg)) {
        return dl_read_code_seg(ctx, seg, seg_off, dst, len);
    }
    return dl_read_data_seg(ctx, seg, seg_off, dst, len);
}

static int dl_read_dyn_str(const rbt_dl_ctx_t *ctx, const rbt_dl_mod_t *mod,
                           uint64_t str_off, char *out, size_t out_cap) {
    if (!mod->has_strtab || !mod->has_strsz || out_cap == 0U) {
        return RBT_DL_ERR_FORMAT;
    }
    if (str_off >= mod->strsz) {
        return RBT_DL_ERR_FORMAT;
    }
    uint64_t rem = mod->strsz - str_off;
    uint64_t vaddr = 0U;
    if (!dl_add_u64(mod->strtab_vaddr, str_off, &vaddr)) {
        return RBT_DL_ERR_FORMAT;
    }
    size_t max_read = (rem > (uint64_t)out_cap) ? out_cap : (size_t)rem;
    int rc = dl_read_vaddr(ctx, mod, vaddr, out, max_read);
    if (rc != 0) {
        return rc;
    }
    for (size_t i = 0U; i < max_read; i++) {
        if (out[i] == '\0') {
            return RBT_DL_OK;
        }
    }
    /* String was not NUL-terminated within strsz or out_cap. */
    out[0] = '\0';
    return RBT_DL_ERR_FORMAT;
}

static int dl_read_sym_entry(const rbt_dl_ctx_t *ctx, const rbt_dl_mod_t *mod,
                             uint32_t sym_idx, dl_sym_t *out) {
    if (!mod->has_symtab) {
        return RBT_DL_ERR_FORMAT;
    }
    if (sym_idx >= mod->sym_count) {
        return RBT_DL_ERR_FORMAT;
    }
    uint64_t byte_off = 0U;
    uint64_t sym_va = 0U;
    if (!dl_mul_u64((uint64_t)sym_idx, DL_SYM_SIZE, &byte_off) ||
        !dl_add_u64(mod->symtab_vaddr, byte_off, &sym_va)) {
        return RBT_DL_ERR_FORMAT;
    }
    uint8_t raw[DL_SYM_SIZE];
    int rc = dl_read_vaddr(ctx, mod, sym_va, raw, sizeof(raw));
    if (rc != 0) {
        return rc;
    }
    dl_decode_sym(raw, out);
    return RBT_DL_OK;
}

static bool dl_sym_to_runtime_va(const rbt_dl_mod_t *mod, const dl_sym_t *sym,
                                 uint64_t *out_va) {
    if (sym->st_shndx == DL_SHN_UNDEF || sym->st_shndx == DL_SHN_COMMON) {
        return false;
    }
    if (sym->st_shndx == DL_SHN_ABS) {
        *out_va = sym->st_value;
        return true;
    }
    return dl_vaddr_to_mapped(mod, sym->st_value, 0U, out_va);
}

/* Lookup a defined symbol strictly inside `mod` only, returning both the
 * mapped runtime VA and raw Elf64_Sym entry if requested.
 */
static bool dl_lookup_in_mod_ex(const rbt_dl_ctx_t *ctx, const rbt_dl_mod_t *mod,
                                const char *name, uint64_t *out_va,
                                dl_sym_t *out_sym) {
    if (!mod->has_symtab || !mod->has_strtab || !mod->has_strsz || mod->sym_count == 0U) {
        return false;
    }

    char sbuf[RBT_DL_NAME_MAX];

    /* 1. Fast path: SysV DT_HASH */
    if (mod->has_hash) {
        uint8_t hdr[8];
        if (dl_read_vaddr(ctx, mod, mod->hash_vaddr, hdr, sizeof(hdr)) == 0) {
            uint32_t nbucket = dl_get_u32(hdr + 0U);
            uint32_t nchain  = dl_get_u32(hdr + 4U);
            if (nbucket > 0U && nchain > 0U && nchain <= mod->sym_count) {
                uint32_t h = dl_sysv_hash(name);
                uint32_t b = h % nbucket;
                uint64_t buck_va = mod->hash_vaddr + 8ULL + (uint64_t)b * 4ULL;
                uint8_t idx_raw[4];
                if (dl_read_vaddr(ctx, mod, buck_va, idx_raw, 4U) == 0) {
                    uint32_t idx = dl_get_u32(idx_raw);
                    uint32_t steps = 0U;
                    while (idx != 0U && idx < nchain && steps < nchain) {
                        dl_sym_t sym;
                        if (dl_read_sym_entry(ctx, mod, idx, &sym) != 0) {
                            break;
                        }
                        if (sym.st_shndx != DL_SHN_UNDEF &&
                            dl_read_dyn_str(ctx, mod, sym.st_name, sbuf, sizeof(sbuf)) == 0 &&
                            dl_streq(sbuf, name)) {
                            if (out_sym != NULL) {
                                *out_sym = sym;
                            }
                            return (out_va == NULL) || dl_sym_to_runtime_va(mod, &sym, out_va);
                        }
                        uint64_t chain_va = mod->hash_vaddr + 8ULL +
                                            ((uint64_t)nbucket + (uint64_t)idx) * 4ULL;
                        if (dl_read_vaddr(ctx, mod, chain_va, idx_raw, 4U) != 0) {
                            break;
                        }
                        idx = dl_get_u32(idx_raw);
                        steps++;
                    }
                    return false;
                }
            }
        }
    }

    /* 2. GNU DT_GNU_HASH */
    if (mod->has_gnu_hash) {
        uint8_t hdr[16];
        if (dl_read_vaddr(ctx, mod, mod->gnu_hash_vaddr, hdr, sizeof(hdr)) == 0) {
            uint32_t nbuckets    = dl_get_u32(hdr + 0U);
            uint32_t symoffset   = dl_get_u32(hdr + 4U);
            uint32_t bloom_size  = dl_get_u32(hdr + 8U);
            uint32_t bloom_shift = dl_get_u32(hdr + 12U);
            if (nbuckets > 0U && bloom_size > 0U) {
                uint32_t h = dl_gnu_hash(name);
                uint64_t bloom_va = mod->gnu_hash_vaddr + 16ULL +
                                    (uint64_t)((h / 64U) % bloom_size) * 8ULL;
                uint8_t wraw[8];
                if (dl_read_vaddr(ctx, mod, bloom_va, wraw, 8U) == 0) {
                    uint64_t word = dl_get_u64(wraw);
                    uint64_t mask = (1ULL << (h & 63U)) |
                                    (1ULL << ((h >> (bloom_shift & 63U)) & 63U));
                    if ((word & mask) != mask) {
                        return false;
                    }
                    uint64_t buckets_va = mod->gnu_hash_vaddr + 16ULL +
                                          (uint64_t)bloom_size * 8ULL;
                    uint64_t buck_va = buckets_va + (uint64_t)(h % nbuckets) * 4ULL;
                    uint8_t iraw[4];
                    if (dl_read_vaddr(ctx, mod, buck_va, iraw, 4U) == 0) {
                        uint32_t idx = dl_get_u32(iraw);
                        if (idx < symoffset) {
                            return false;
                        }
                        uint64_t chains_va = buckets_va + (uint64_t)nbuckets * 4ULL;
                        uint32_t steps = 0U;
                        while (idx < mod->sym_count && steps < mod->sym_count) {
                            uint64_t cva = chains_va + (uint64_t)(idx - symoffset) * 4ULL;
                            uint8_t craw[4];
                            if (dl_read_vaddr(ctx, mod, cva, craw, 4U) != 0) {
                                break;
                            }
                            uint32_t cval = dl_get_u32(craw);
                            if ((cval & ~1U) == (h & ~1U)) {
                                dl_sym_t sym;
                                if (dl_read_sym_entry(ctx, mod, idx, &sym) != 0) {
                                    break;
                                }
                                if (sym.st_shndx != DL_SHN_UNDEF &&
                                    dl_read_dyn_str(ctx, mod, sym.st_name, sbuf, sizeof(sbuf)) == 0 &&
                                    dl_streq(sbuf, name)) {
                                    if (out_sym != NULL) {
                                        *out_sym = sym;
                                    }
                                    return (out_va == NULL) || dl_sym_to_runtime_va(mod, &sym, out_va);
                                }
                            }
                            if ((cval & 1U) != 0U) {
                                break;
                            }
                            idx++;
                            steps++;
                        }
                        return false;
                    }
                }
            }
        }
    }

    /* 3. Segment-bounded DT_SYMTAB linear fallback */
    for (uint32_t i = 1U; i < mod->sym_count; i++) {
        dl_sym_t sym;
        if (dl_read_sym_entry(ctx, mod, i, &sym) != 0) {
            break;
        }
        if (sym.st_shndx == DL_SHN_UNDEF) {
            continue;
        }
        if (dl_read_dyn_str(ctx, mod, sym.st_name, sbuf, sizeof(sbuf)) == 0 &&
            dl_streq(sbuf, name)) {
            if (out_sym != NULL) {
                *out_sym = sym;
            }
            return (out_va == NULL) || dl_sym_to_runtime_va(mod, &sym, out_va);
        }
    }
    return false;
}

static bool dl_lookup_in_deps_ex(const rbt_dl_ctx_t *ctx, int32_t mod_idx,
                                 const char *name, uint32_t *visited_mask,
                                 bool include_self, uint64_t *out_va,
                                 const rbt_dl_mod_t **out_mod,
                                 dl_sym_t *out_sym) {
    if (mod_idx < 0 || (uint32_t)mod_idx >= RBT_DL_MAX_MODS) {
        return false;
    }
    uint32_t bit = 1U << (uint32_t)mod_idx;
    if ((*visited_mask & bit) != 0U) {
        return false;
    }
    *visited_mask |= bit;

    const rbt_dl_mod_t *mod = &ctx->mods[mod_idx];
    if (mod->state != RBT_DL_MOD_LOADED) {
        return false;
    }
    if (include_self && dl_lookup_in_mod_ex(ctx, mod, name, out_va, out_sym)) {
        if (out_mod != NULL) {
            *out_mod = mod;
        }
        return true;
    }
    for (uint32_t i = 0U; i < mod->dep_count; i++) {
        if (dl_lookup_in_deps_ex(ctx, mod->deps[i], name, visited_mask, true,
                                 out_va, out_mod, out_sym)) {
            return true;
        }
    }
    return false;
}

static bool dl_lookup_in_deps(const rbt_dl_ctx_t *ctx, int32_t mod_idx,
                              const char *name, uint32_t *visited_mask,
                              bool include_self, uint64_t *out_va) {
    return dl_lookup_in_deps_ex(ctx, mod_idx, name, visited_mask, include_self,
                                out_va, NULL, NULL);
}

static bool dl_lookup_host_sym(const rbt_dl_ctx_t *ctx, const char *name,
                               uint64_t *out_va) {
    if (ctx->host_syms == NULL || ctx->host_sym_count == 0U) {
        return false;
    }
    for (size_t i = 0U; i < ctx->host_sym_count; i++) {
        if (ctx->host_syms[i].name != NULL &&
            dl_streq(ctx->host_syms[i].name, name)) {
            *out_va = ctx->host_syms[i].addr;
            return true;
        }
    }
    return false;
}

static int32_t dl_mod_index(const rbt_dl_ctx_t *ctx, const rbt_dl_handle_t handle) {
    if (ctx == NULL || handle == NULL) {
        return -1;
    }
    for (uint32_t i = 0U; i < RBT_DL_MAX_MODS; i++) {
        if ((const void *)&ctx->mods[i] == handle) {
            return (int32_t)i;
        }
    }
    return -1;
}

static void dl_release_mod_resources(rbt_dl_ctx_t *ctx, rbt_dl_mod_t *mod,
                                     bool close_deps) {
    if (close_deps) {
        for (uint32_t i = 0U; i < mod->dep_count; i++) {
            int32_t dep_idx = mod->deps[i];
            if (dep_idx >= 0 && (uint32_t)dep_idx < RBT_DL_MAX_MODS) {
                (void)rbt_dl_close(ctx, &ctx->mods[dep_idx]);
            }
        }
    }
    for (uint32_t i = 0U; i < mod->seg_count; i++) {
        rbt_dl_seg_t *seg = &mod->segs[i];
        if (!seg->allocated) {
            continue;
        }
        if (dl_seg_uses_dual(seg)) {
            /* Strictly NEVER free sealed CodeRx/RO regions; only rollback unsealed DualCodeWx. */
            if (!seg->sealed && ctx->ops.free_dual_code != NULL) {
                (void)ctx->ops.free_dual_code(ctx->ops.ctx, seg->region_id);
            }
        } else {
            (void)ctx->ops.free_data(ctx->ops.ctx, seg->mapped_va, seg->page_count);
        }
        seg->allocated = false;
    }
    dl_memset(mod, 0U, sizeof(*mod));
}

static bool dl_segs_overlap_pages(const rbt_dl_seg_t *a, const rbt_dl_seg_t *b) {
    return (a->vaddr_start < b->vaddr_end) && (b->vaddr_start < a->vaddr_end);
}

static int dl_apply_rela_table(rbt_dl_ctx_t *ctx, rbt_dl_mod_t *mod,
                               int32_t mod_idx,
                               uint64_t table_vaddr, uint64_t table_bytes) {
    if (table_bytes == 0U) {
        return RBT_DL_OK;
    }
    if ((table_bytes % DL_RELA_SIZE) != 0U) {
        dl_set_err(ctx, "relocation table size not aligned to Elf64_Rela");
        return RBT_DL_ERR_FORMAT;
    }
    if (dl_find_seg_const(mod, table_vaddr, table_bytes, NULL) == NULL) {
        dl_set_err(ctx, "relocation table out of loaded segment bounds");
        return RBT_DL_ERR_FORMAT;
    }

    uint64_t count = table_bytes / DL_RELA_SIZE;
    for (uint64_t i = 0U; i < count; i++) {
        uint8_t raw[DL_RELA_SIZE];
        uint64_t entry_va = table_vaddr + i * DL_RELA_SIZE;
        if (dl_read_vaddr(ctx, mod, entry_va, raw, sizeof(raw)) != 0) {
            dl_set_err(ctx, "failed to read relocation entry");
            return RBT_DL_ERR_FORMAT;
        }
        dl_rela_t rela;
        dl_decode_rela(raw, &rela);

        uint32_t rtype = DL_ELF64_R_TYPE(rela.r_info);
        uint32_t sym_idx = DL_ELF64_R_SYM(rela.r_info);

        if (rtype == DL_R_X86_64_NONE) {
            continue;
        }

        uint64_t target_off = 0U;
        rbt_dl_seg_t *tseg = dl_find_seg_mut(mod, rela.r_offset, 8ULL, &target_off);
        if (tseg == NULL) {
            dl_set_err(ctx, "relocation offset out of loaded segment bounds");
            return RBT_DL_ERR_RELOC;
        }
        /* Reject relocations targeting pure RO segments or already-sealed CodeRx. */
        if (tseg->is_code) {
            if (tseg->sealed) {
                dl_set_err(ctx, "relocation targets sealed CodeRx segment");
                return RBT_DL_ERR_ACCES;
            }
        } else if (!tseg->is_writable) {
            dl_set_err(ctx, "relocation targets non-writable RO segment");
            return RBT_DL_ERR_ACCES;
        }

        uint64_t value = 0U;
        if (rtype == DL_R_X86_64_RELATIVE) {
            uint64_t target_vaddr = (uint64_t)rela.r_addend;
            if (!dl_vaddr_to_mapped(mod, target_vaddr, 0U, &value)) {
                dl_set_err(ctx, "R_X86_64_RELATIVE addend out of segment bounds");
                return RBT_DL_ERR_RELOC;
            }
        } else if (rtype == DL_R_X86_64_DTPMOD64) {
            if (sym_idx == 0U) {
                if (!mod->has_tls) {
                    dl_set_err(ctx, "R_X86_64_DTPMOD64 without PT_TLS segment");
                    return RBT_DL_ERR_RELOC;
                }
                value = mod->tls_modid;
            } else {
                dl_sym_t sym;
                if (dl_read_sym_entry(ctx, mod, sym_idx, &sym) != 0) {
                    dl_set_err(ctx, "DTPMOD64 symbol index out of bounds");
                    return RBT_DL_ERR_RELOC;
                }
                if (sym.st_shndx != DL_SHN_UNDEF) {
                    if (!mod->has_tls) {
                        dl_set_err(ctx, "R_X86_64_DTPMOD64 without PT_TLS segment");
                        return RBT_DL_ERR_RELOC;
                    }
                    value = mod->tls_modid;
                } else {
                    char sname[RBT_DL_NAME_MAX];
                    sname[0] = '\0';
                    if (dl_read_dyn_str(ctx, mod, sym.st_name, sname, sizeof(sname)) != 0) {
                        dl_set_err(ctx, "DTPMOD64 symbol name out of bounds");
                        return RBT_DL_ERR_RELOC;
                    }
                    uint32_t visited = 1U << (uint32_t)mod_idx;
                    const rbt_dl_mod_t *def_mod = NULL;
                    bool found = false;
                    for (uint32_t d = 0U; d < mod->dep_count; d++) {
                        if (dl_lookup_in_deps_ex(ctx, mod->deps[d], sname, &visited,
                                                 true, NULL, &def_mod, NULL)) {
                            found = true;
                            break;
                        }
                    }
                    if (found && def_mod != NULL && def_mod->has_tls) {
                        value = def_mod->tls_modid;
                    } else if (DL_ELF64_ST_BIND(sym.st_info) == DL_STB_WEAK) {
                        value = 0U;
                    } else {
                        dl_set_err2(ctx, "unresolved TLS symbol: ", sname);
                        return RBT_DL_ERR_RELOC;
                    }
                }
            }
        } else if (rtype == DL_R_X86_64_DTPOFF64) {
            if (sym_idx == 0U) {
                value = (uint64_t)rela.r_addend;
            } else {
                dl_sym_t sym;
                if (dl_read_sym_entry(ctx, mod, sym_idx, &sym) != 0) {
                    dl_set_err(ctx, "DTPOFF64 symbol index out of bounds");
                    return RBT_DL_ERR_RELOC;
                }
                if (sym.st_shndx != DL_SHN_UNDEF) {
                    value = sym.st_value + (uint64_t)rela.r_addend;
                } else {
                    char sname[RBT_DL_NAME_MAX];
                    sname[0] = '\0';
                    if (dl_read_dyn_str(ctx, mod, sym.st_name, sname, sizeof(sname)) != 0) {
                        dl_set_err(ctx, "DTPOFF64 symbol name out of bounds");
                        return RBT_DL_ERR_RELOC;
                    }
                    uint32_t visited = 1U << (uint32_t)mod_idx;
                    dl_sym_t def_sym;
                    dl_memset(&def_sym, 0U, sizeof(def_sym));
                    bool found = false;
                    for (uint32_t d = 0U; d < mod->dep_count; d++) {
                        if (dl_lookup_in_deps_ex(ctx, mod->deps[d], sname, &visited,
                                                 true, NULL, NULL, &def_sym)) {
                            found = true;
                            break;
                        }
                    }
                    if (found) {
                        value = def_sym.st_value + (uint64_t)rela.r_addend;
                    } else if (DL_ELF64_ST_BIND(sym.st_info) == DL_STB_WEAK) {
                        value = 0U;
                    } else {
                        dl_set_err2(ctx, "unresolved TLS symbol: ", sname);
                        return RBT_DL_ERR_RELOC;
                    }
                }
            }
        } else if (rtype == DL_R_X86_64_GLOB_DAT ||
                   rtype == DL_R_X86_64_JUMP_SLOT ||
                   rtype == DL_R_X86_64_64) {
            dl_sym_t sym;
            if (dl_read_sym_entry(ctx, mod, sym_idx, &sym) != 0) {
                dl_set_err(ctx, "relocation symbol index out of bounds");
                return RBT_DL_ERR_RELOC;
            }
            uint64_t sym_va = 0U;
            bool resolved = false;
            char sname[RBT_DL_NAME_MAX];
            sname[0] = '\0';

            if (sym.st_shndx != DL_SHN_UNDEF) {
                if (!dl_sym_to_runtime_va(mod, &sym, &sym_va)) {
                    dl_set_err(ctx, "defined symbol value out of segment bounds");
                    return RBT_DL_ERR_RELOC;
                }
                resolved = true;
            } else {
                if (dl_read_dyn_str(ctx, mod, sym.st_name, sname, sizeof(sname)) != 0) {
                    dl_set_err(ctx, "relocation symbol name out of bounds");
                    return RBT_DL_ERR_RELOC;
                }
                uint32_t visited = 1U << (uint32_t)mod_idx;
                for (uint32_t d = 0U; d < mod->dep_count; d++) {
                    if (dl_lookup_in_deps(ctx, mod->deps[d], sname, &visited, true, &sym_va)) {
                        resolved = true;
                        break;
                    }
                }
                if (!resolved && dl_lookup_host_sym(ctx, sname, &sym_va)) {
                    resolved = true;
                }
                if (!resolved && DL_ELF64_ST_BIND(sym.st_info) == DL_STB_WEAK) {
                    sym_va = 0U;
                    resolved = true;
                }
            }

            if (!resolved) {
                dl_set_err2(ctx, "unresolved symbol: ", sname);
                return RBT_DL_ERR_RELOC;
            }

            if (rtype == DL_R_X86_64_64) {
                value = sym_va + (uint64_t)rela.r_addend;
            } else {
                value = sym_va;
            }
        } else {
            dl_set_err(ctx, "unsupported ELF64 relocation type");
            return RBT_DL_ERR_RELOC;
        }

        uint8_t out_raw[8];
        dl_put_u64(out_raw, value);
        int rc = RBT_DL_OK;
        if (dl_seg_uses_dual(tseg)) {
            rc = ctx->ops.write_dual_code(ctx->ops.ctx, tseg->region_id,
                                          target_off, out_raw, sizeof(out_raw));
        } else {
            rc = dl_write_data_seg(ctx, tseg, target_off, out_raw, sizeof(out_raw));
        }
        if (rc != 0) {
            dl_set_err(ctx, "failed to write relocated value");
            return rc;
        }
    }
    return RBT_DL_OK;
}

static bool dl_compute_sym_count(const rbt_dl_ctx_t *ctx, rbt_dl_mod_t *mod) {
    if (!mod->has_symtab) {
        mod->sym_count = 0U;
        return true;
    }

    if (mod->has_hash) {
        uint8_t hdr[8];
        if (dl_read_vaddr(ctx, mod, mod->hash_vaddr, hdr, sizeof(hdr)) != 0) {
            return false;
        }
        uint32_t nbucket = dl_get_u32(hdr + 0U);
        uint32_t nchain  = dl_get_u32(hdr + 4U);
        if (nbucket == 0U || nchain == 0U) {
            return false;
        }
        uint64_t words = 0U;
        uint64_t hash_bytes = 0U;
        if (!dl_add_u64((uint64_t)nbucket, (uint64_t)nchain, &words) ||
            !dl_mul_u64(words, 4ULL, &hash_bytes) ||
            !dl_add_u64(hash_bytes, 8ULL, &hash_bytes)) {
            return false;
        }
        if (dl_find_seg_const(mod, mod->hash_vaddr, hash_bytes, NULL) == NULL) {
            return false;
        }
        uint64_t sym_bytes = 0U;
        if (!dl_mul_u64((uint64_t)nchain, DL_SYM_SIZE, &sym_bytes) ||
            dl_find_seg_const(mod, mod->symtab_vaddr, sym_bytes, NULL) == NULL) {
            return false;
        }
        mod->sym_count = nchain;
        return true;
    }

    /* Validate DT_GNU_HASH header/bloom/buckets if present. */
    if (mod->has_gnu_hash) {
        uint8_t hdr[16];
        if (dl_read_vaddr(ctx, mod, mod->gnu_hash_vaddr, hdr, sizeof(hdr)) != 0) {
            return false;
        }
        uint32_t nbuckets   = dl_get_u32(hdr + 0U);
        uint32_t bloom_size = dl_get_u32(hdr + 8U);
        if (nbuckets == 0U || bloom_size == 0U) {
            return false;
        }
        uint64_t bloom_bytes = 0U;
        uint64_t buck_bytes = 0U;
        uint64_t total = 0U;
        if (!dl_mul_u64((uint64_t)bloom_size, 8ULL, &bloom_bytes) ||
            !dl_mul_u64((uint64_t)nbuckets, 4ULL, &buck_bytes) ||
            !dl_add_u64(16ULL, bloom_bytes, &total) ||
            !dl_add_u64(total, buck_bytes, &total)) {
            return false;
        }
        if (dl_find_seg_const(mod, mod->gnu_hash_vaddr, total, NULL) == NULL) {
            return false;
        }
    }

    /* Bound symbol table size strictly by containing segment (and strtab if adjacent). */
    const rbt_dl_seg_t *seg = dl_find_seg_const(mod, mod->symtab_vaddr, DL_SYM_SIZE, NULL);
    if (seg == NULL) {
        return false;
    }
    uint64_t avail = (seg->p_vaddr + seg->p_memsz) - mod->symtab_vaddr;
    if (mod->has_strtab && mod->strtab_vaddr > mod->symtab_vaddr &&
        mod->strtab_vaddr <= seg->p_vaddr + seg->p_memsz) {
        uint64_t gap = mod->strtab_vaddr - mod->symtab_vaddr;
        if (gap < avail) {
            avail = gap;
        }
    }
    if (mod->has_gnu_hash && mod->gnu_hash_vaddr > mod->symtab_vaddr &&
        mod->gnu_hash_vaddr <= seg->p_vaddr + seg->p_memsz) {
        uint64_t gap = mod->gnu_hash_vaddr - mod->symtab_vaddr;
        if (gap < avail) {
            avail = gap;
        }
    }
    uint64_t count = avail / DL_SYM_SIZE;
    if (count > (uint64_t)RBT_DL_MAX_SYMS_SCAN) {
        count = (uint64_t)RBT_DL_MAX_SYMS_SCAN;
    }
    mod->sym_count = (uint32_t)count;
    return mod->sym_count > 0U;
}

static int dl_load_segment(rbt_dl_ctx_t *ctx, uint64_t file_handle,
                           rbt_dl_seg_t *seg) {
    uint64_t page_off = seg->p_vaddr & ((uint64_t)RBT_DL_PAGE_SIZE - 1ULL);
    uint64_t span = 0U;
    uint64_t aligned_span = 0U;
    if (!dl_add_u64(page_off, seg->p_memsz, &span) ||
        !dl_align_up_page(span, &aligned_span)) {
        return RBT_DL_ERR_FORMAT;
    }
    uint64_t page_count = aligned_span / (uint64_t)RBT_DL_PAGE_SIZE;
    if (page_count == 0U) {
        return RBT_DL_ERR_FORMAT;
    }
    seg->page_count = page_count;

    if (dl_seg_uses_dual(seg)) {
        uint64_t rid = 0U;
        uint64_t rx_va = 0U;
        int rc = ctx->ops.alloc_dual_code(ctx->ops.ctx, page_count, &rid, &rx_va);
        if (rc != 0) {
            return rc;
        }
        seg->region_id = rid;
        seg->mapped_va = rx_va;
        seg->allocated = true;
        seg->sealed = false;
    } else {
        uint64_t va = 0U;
        int rc = ctx->ops.alloc_data(ctx->ops.ctx, page_count, &va);
        if (rc != 0) {
            return rc;
        }
        seg->mapped_va = va;
        seg->allocated = true;
    }

    /* Zero-fill leading page padding. */
    if (page_off > 0U) {
        int rc = dl_zero_seg_range(ctx, seg, 0U, page_off);
        if (rc != 0) {
            return rc;
        }
    }

    /* Stream file bytes in small fixed stack chunks. */
    uint8_t buf[DL_IO_CHUNK];
    uint64_t done = 0U;
    while (done < seg->p_filesz) {
        uint64_t rem = seg->p_filesz - done;
        size_t chunk = (rem > (uint64_t)sizeof(buf)) ? sizeof(buf) : (size_t)rem;
        int rc = ctx->ops.read_lib(ctx->ops.ctx, file_handle,
                                   seg->p_offset + done, buf, chunk);
        if (rc != 0) {
            return rc;
        }
        if (dl_seg_uses_dual(seg)) {
            rc = ctx->ops.write_dual_code(ctx->ops.ctx, seg->region_id,
                                          page_off + done, buf, chunk);
        } else {
            rc = dl_write_data_seg(ctx, seg, page_off + done, buf, chunk);
        }
        if (rc != 0) {
            return rc;
        }
        done += (uint64_t)chunk;
    }

    /* Zero-fill BSS and trailing page remainder. */
    uint64_t tail_start = page_off + seg->p_filesz;
    uint64_t total_bytes = page_count * (uint64_t)RBT_DL_PAGE_SIZE;
    if (tail_start < total_bytes) {
        int rc = dl_zero_seg_range(ctx, seg, tail_start, total_bytes - tail_start);
        if (rc != 0) {
            return rc;
        }
    }

    return RBT_DL_OK;
}

/* --- Public API --- */

int rbt_dl_init(rbt_dl_ctx_t *ctx,
                const rbt_dl_ops_t *ops,
                const rbt_dl_host_sym_t *host_syms,
                size_t host_sym_count) {
    if (ctx == NULL || ops == NULL) {
        return RBT_DL_ERR_INVAL;
    }
    if (ops->open_lib == NULL || ops->read_lib == NULL || ops->close_lib == NULL ||
        ops->alloc_dual_code == NULL || ops->write_dual_code == NULL ||
        ops->seal_code_rx == NULL || ops->alloc_data == NULL ||
        ops->free_data == NULL) {
        return RBT_DL_ERR_INVAL;
    }
    if (host_sym_count > 0U && host_syms == NULL) {
        return RBT_DL_ERR_INVAL;
    }
    dl_memset(ctx, 0U, sizeof(*ctx));
    ctx->ops = *ops;
    ctx->host_syms = host_syms;
    ctx->host_sym_count = host_sym_count;
    /* Reserve module ID 1 for the host executable when PT_TLS is present. */
    ctx->next_tls_modid = 2U;
    return RBT_DL_OK;
}

const char *rbt_dl_error(rbt_dl_ctx_t *ctx) {
    if (ctx == NULL || !ctx->has_error) {
        return NULL;
    }
    ctx->has_error = false;
    return ctx->last_error;
}

rbt_dl_handle_t rbt_dl_open(rbt_dl_ctx_t *ctx, const char *soname) {
    if (ctx == NULL || soname == NULL || soname[0] == '\0') {
        if (ctx != NULL) {
            dl_set_err(ctx, "invalid soname");
        }
        return NULL;
    }
    if (ctx->load_depth == 0U) {
        dl_err_clear(ctx);
    }
    if (dl_strlen(soname) >= RBT_DL_NAME_MAX) {
        dl_set_err(ctx, "soname too long");
        return NULL;
    }

    /* Check already loaded or currently loading modules (refcount + cycle detection). */
    for (uint32_t i = 0U; i < RBT_DL_MAX_MODS; i++) {
        rbt_dl_mod_t *m = &ctx->mods[i];
        if (m->state == RBT_DL_MOD_FREE) {
            continue;
        }
        if (dl_streq(m->name, soname) ||
            (m->soname[0] != '\0' && dl_streq(m->soname, soname))) {
            if (m->state == RBT_DL_MOD_LOADING) {
                dl_set_err2(ctx, "circular dependency detected: ", soname);
                return NULL;
            }
            if (m->state == RBT_DL_MOD_CLOSING) {
                dl_set_err2(ctx, "module is currently closing: ", soname);
                return NULL;
            }
            if (m->refcount == UINT32_MAX) {
                dl_set_err(ctx, "module refcount overflow");
                return NULL;
            }
            m->refcount++;
            return m;
        }
    }

    if (ctx->load_depth >= RBT_DL_MAX_DEPTH) {
        dl_set_err(ctx, "DT_NEEDED recursion depth exceeded");
        return NULL;
    }

    int32_t slot_idx = -1;
    for (uint32_t i = 0U; i < RBT_DL_MAX_MODS; i++) {
        if (ctx->mods[i].state == RBT_DL_MOD_FREE) {
            slot_idx = (int32_t)i;
            break;
        }
    }
    if (slot_idx < 0) {
        dl_set_err(ctx, "module table full");
        return NULL;
    }

    uint64_t file_size = 0U;
    uint64_t file_handle = 0U;
    if (ctx->ops.open_lib(ctx->ops.ctx, soname, &file_size, &file_handle) != 0) {
        dl_set_err2(ctx, "cannot open library: ", soname);
        return NULL;
    }

    bool file_open = true;
    rbt_dl_mod_t *mod = &ctx->mods[slot_idx];
    dl_memset(mod, 0U, sizeof(*mod));
    mod->state = RBT_DL_MOD_LOADING;
    {
        size_t nlen = dl_strlen(soname);
        dl_memcpy(mod->name, soname, nlen + 1U);
    }

    if (file_size < DL_EHDR_SIZE || file_size > RBT_DL_MAX_FILE_SIZE) {
        dl_set_err(ctx, "invalid ELF file size");
        goto fail;
    }

    uint8_t ehdr_raw[DL_EHDR_SIZE];
    if (ctx->ops.read_lib(ctx->ops.ctx, file_handle, 0U, ehdr_raw, sizeof(ehdr_raw)) != 0) {
        dl_set_err(ctx, "failed to read ELF header");
        goto fail;
    }
    dl_ehdr_t ehdr;
    dl_decode_ehdr(ehdr_raw, &ehdr);

    if (ehdr.e_ident[0] != 0x7fU || ehdr.e_ident[1] != (uint8_t)'E' ||
        ehdr.e_ident[2] != (uint8_t)'L' || ehdr.e_ident[3] != (uint8_t)'F') {
        dl_set_err(ctx, "invalid ELF magic");
        goto fail;
    }
    if (ehdr.e_ident[DL_EI_CLASS] != DL_ELFCLASS64 ||
        ehdr.e_ident[DL_EI_DATA] != DL_ELFDATA2LSB ||
        ehdr.e_ident[DL_EI_VERSION] != DL_EV_CURRENT ||
        ehdr.e_version != DL_EV_CURRENT) {
        dl_set_err(ctx, "unsupported ELF class/endian/version (require ELF64 LE)");
        goto fail;
    }
    if (ehdr.e_type != DL_ET_DYN) {
        dl_set_err(ctx, "unsupported ELF type (require ET_DYN)");
        goto fail;
    }
    if (ehdr.e_machine != DL_EM_X86_64) {
        dl_set_err(ctx, "unsupported ELF machine (require EM_X86_64)");
        goto fail;
    }
    if (ehdr.e_phentsize != DL_PHDR_SIZE ||
        ehdr.e_phnum == 0U || ehdr.e_phnum > RBT_DL_MAX_PHDRS) {
        dl_set_err(ctx, "invalid ELF program header table");
        goto fail;
    }
    uint64_t ph_bytes = 0U;
    uint64_t ph_end = 0U;
    if (!dl_mul_u64((uint64_t)ehdr.e_phnum, DL_PHDR_SIZE, &ph_bytes) ||
        !dl_add_u64(ehdr.e_phoff, ph_bytes, &ph_end) ||
        ph_end > file_size) {
        dl_set_err(ctx, "ELF program header table out of bounds");
        goto fail;
    }

    /* Validate all program headers before allocating any memory. */
    bool has_dyn = false;
    bool has_pt_phdr = false;
    uint64_t dyn_off = 0U;
    uint64_t dyn_filesz = 0U;
    uint64_t pt_phdr_vaddr = 0U;
    mod->phnum = ehdr.e_phnum;
    mod->phentsize = ehdr.e_phentsize;

    for (uint16_t i = 0U; i < ehdr.e_phnum; i++) {
        uint8_t phdr_raw[DL_PHDR_SIZE];
        uint64_t off = ehdr.e_phoff + (uint64_t)i * DL_PHDR_SIZE;
        if (ctx->ops.read_lib(ctx->ops.ctx, file_handle, off, phdr_raw, sizeof(phdr_raw)) != 0) {
            dl_set_err(ctx, "failed to read program header");
            goto fail;
        }
        dl_phdr_t ph;
        dl_decode_phdr(phdr_raw, &ph);

        if (ph.p_type == DL_PT_LOAD) {
            /* STRICT W^X enforcement: never load PF_W | PF_X segments. */
            if ((ph.p_flags & (DL_PF_W | DL_PF_X)) == (DL_PF_W | DL_PF_X)) {
                dl_set_err(ctx, "strict W^X violation: RWX PT_LOAD rejected");
                goto fail;
            }
            if (ph.p_filesz > ph.p_memsz) {
                dl_set_err(ctx, "invalid PT_LOAD: p_filesz > p_memsz");
                goto fail;
            }
            uint64_t file_end = 0U;
            if (!dl_add_u64(ph.p_offset, ph.p_filesz, &file_end) || file_end > file_size) {
                dl_set_err(ctx, "PT_LOAD file range out of bounds");
                goto fail;
            }
            uint64_t mem_end = 0U;
            if (!dl_add_u64(ph.p_vaddr, ph.p_memsz, &mem_end)) {
                dl_set_err(ctx, "PT_LOAD vaddr + memsz integer overflow");
                goto fail;
            }
            if (ph.p_memsz == 0U) {
                continue;
            }
            if (ph.p_align > 1ULL) {
                if ((ph.p_align & (ph.p_align - 1ULL)) != 0ULL) {
                    dl_set_err(ctx, "PT_LOAD p_align is not a power of two");
                    goto fail;
                }
                if ((ph.p_vaddr & (ph.p_align - 1ULL)) !=
                    (ph.p_offset & (ph.p_align - 1ULL))) {
                    dl_set_err(ctx, "PT_LOAD p_vaddr/p_offset alignment mismatch");
                    goto fail;
                }
            }
            if (mod->seg_count >= RBT_DL_MAX_SEGS) {
                dl_set_err(ctx, "too many PT_LOAD segments");
                goto fail;
            }

            uint64_t vaddr_start = ph.p_vaddr & ~((uint64_t)RBT_DL_PAGE_SIZE - 1ULL);
            uint64_t vaddr_end = 0U;
            if (!dl_align_up_page(mem_end, &vaddr_end)) {
                dl_set_err(ctx, "PT_LOAD page-aligned end integer overflow");
                goto fail;
            }

            rbt_dl_seg_t *seg = &mod->segs[mod->seg_count];
            seg->vaddr_start = vaddr_start;
            seg->vaddr_end   = vaddr_end;
            seg->p_vaddr     = ph.p_vaddr;
            seg->p_offset    = ph.p_offset;
            seg->p_filesz    = ph.p_filesz;
            seg->p_memsz     = ph.p_memsz;
            seg->p_flags     = ph.p_flags;
            seg->is_code     = (ph.p_flags & DL_PF_X) != 0U;
            seg->is_writable = (ph.p_flags & DL_PF_W) != 0U;
            seg->is_ro       = (!seg->is_code && !seg->is_writable);
            seg->sealed      = false;
            seg->allocated   = false;

            if (!has_pt_phdr && ph.p_offset <= ehdr.e_phoff &&
                ehdr.e_phoff - ph.p_offset <= ph.p_filesz &&
                ph_bytes <= ph.p_filesz - (ehdr.e_phoff - ph.p_offset)) {
                mod->phdr_vaddr = ph.p_vaddr + (ehdr.e_phoff - ph.p_offset);
            }

            for (uint32_t j = 0U; j < mod->seg_count; j++) {
                if (dl_segs_overlap_pages(&mod->segs[j], seg)) {
                    dl_set_err(ctx, "overlapping PT_LOAD page ranges rejected");
                    goto fail;
                }
            }
            mod->seg_count++;
        } else if (ph.p_type == DL_PT_PHDR) {
            has_pt_phdr = true;
            pt_phdr_vaddr = ph.p_vaddr;
        } else if (ph.p_type == DL_PT_TLS) {
            if (mod->has_tls) {
                dl_set_err(ctx, "multiple PT_TLS segments rejected");
                goto fail;
            }
            if (ph.p_filesz > ph.p_memsz) {
                dl_set_err(ctx, "invalid PT_TLS: p_filesz > p_memsz");
                goto fail;
            }
            uint64_t tls_mem_end = 0U;
            if (!dl_add_u64(ph.p_vaddr, ph.p_memsz, &tls_mem_end)) {
                dl_set_err(ctx, "PT_TLS vaddr + memsz integer overflow");
                goto fail;
            }
            if (ph.p_filesz > 0U) {
                uint64_t tls_file_end = 0U;
                if (!dl_add_u64(ph.p_offset, ph.p_filesz, &tls_file_end) ||
                    tls_file_end > file_size) {
                    dl_set_err(ctx, "PT_TLS file range out of bounds");
                    goto fail;
                }
            }
            mod->has_tls    = true;
            mod->tls_vaddr  = ph.p_vaddr;
            mod->tls_filesz = ph.p_filesz;
            mod->tls_memsz  = ph.p_memsz;
            mod->tls_align  = (ph.p_align > 0U) ? ph.p_align : 1U;
            mod->tls_modid  = (ctx->next_tls_modid > 0U) ? ctx->next_tls_modid++ : 2U;
            if (ctx->next_tls_modid == 0U) {
                dl_set_err(ctx, "TLS module ID overflow");
                goto fail;
            }
        } else if (ph.p_type == DL_PT_DYNAMIC) {
            if (has_dyn) {
                dl_set_err(ctx, "multiple PT_DYNAMIC segments rejected");
                goto fail;
            }
            uint64_t dyn_end = 0U;
            if (!dl_add_u64(ph.p_offset, ph.p_filesz, &dyn_end) ||
                dyn_end > file_size ||
                (ph.p_filesz % DL_DYN_SIZE) != 0U) {
                dl_set_err(ctx, "invalid PT_DYNAMIC bounds");
                goto fail;
            }
            has_dyn = true;
            dyn_off = ph.p_offset;
            dyn_filesz = ph.p_filesz;
        }
    }

    if (mod->seg_count == 0U) {
        dl_set_err(ctx, "no loadable PT_LOAD segments found");
        goto fail;
    }
    if (!has_dyn) {
        dl_set_err(ctx, "missing PT_DYNAMIC segment");
        goto fail;
    }

    if (has_pt_phdr) {
        mod->phdr_vaddr = pt_phdr_vaddr;
    }

    /* Map and populate all validated PT_LOAD segments. */
    for (uint32_t i = 0U; i < mod->seg_count; i++) {
        if (dl_load_segment(ctx, file_handle, &mod->segs[i]) != 0) {
            dl_set_err(ctx, "failed to allocate or load segment");
            goto fail;
        }
    }
    {
        uint32_t low = 0U;
        for (uint32_t i = 1U; i < mod->seg_count; i++) {
            if (mod->segs[i].vaddr_start < mod->segs[low].vaddr_start) {
                low = i;
            }
        }
        mod->load_bias = mod->segs[low].mapped_va - mod->segs[low].vaddr_start;
    }

    /* Parse PT_DYNAMIC entries. */
    uint64_t needed_offs[RBT_DL_MAX_NEEDED];
    uint32_t needed_count = 0U;
    uint64_t dyn_entries = dyn_filesz / DL_DYN_SIZE;
    if (dyn_entries > RBT_DL_MAX_DYN_ENTRIES) {
        dyn_entries = RBT_DL_MAX_DYN_ENTRIES;
    }

    bool has_relasz = false;
    bool has_pltrelsz = false;
    bool has_init_arraysz = false;
    bool has_fini_arraysz = false;
    bool has_soname = false;
    uint64_t soname_off = 0U;
    uint64_t init_vaddr = 0U;
    uint64_t fini_vaddr = 0U;

    for (uint64_t i = 0U; i < dyn_entries; i++) {
        uint8_t dyn_raw[DL_DYN_SIZE];
        if (ctx->ops.read_lib(ctx->ops.ctx, file_handle,
                              dyn_off + i * DL_DYN_SIZE,
                              dyn_raw, sizeof(dyn_raw)) != 0) {
            dl_set_err(ctx, "failed to read PT_DYNAMIC entry");
            goto fail;
        }
        dl_dyn_t dyn;
        dl_decode_dyn(dyn_raw, &dyn);

        if (dyn.d_tag == DL_DT_NULL) {
            break;
        }
        switch (dyn.d_tag) {
        case DL_DT_NEEDED:
            if (needed_count >= RBT_DL_MAX_NEEDED) {
                dl_set_err(ctx, "too many DT_NEEDED dependencies");
                goto fail;
            }
            needed_offs[needed_count++] = dyn.d_val;
            break;
        case DL_DT_STRTAB:
            mod->strtab_vaddr = dyn.d_val;
            mod->has_strtab = true;
            break;
        case DL_DT_STRSZ:
            mod->strsz = dyn.d_val;
            mod->has_strsz = true;
            break;
        case DL_DT_SYMTAB:
            mod->symtab_vaddr = dyn.d_val;
            mod->has_symtab = true;
            break;
        case DL_DT_SYMENT:
            if (dyn.d_val != DL_SYM_SIZE) {
                dl_set_err(ctx, "invalid DT_SYMENT size");
                goto fail;
            }
            break;
        case DL_DT_HASH:
            mod->hash_vaddr = dyn.d_val;
            mod->has_hash = true;
            break;
        case DL_DT_GNU_HASH:
            mod->gnu_hash_vaddr = dyn.d_val;
            mod->has_gnu_hash = true;
            break;
        case DL_DT_RELA:
            mod->rela_vaddr = dyn.d_val;
            mod->has_rela = true;
            break;
        case DL_DT_RELASZ:
            mod->relasz = dyn.d_val;
            has_relasz = true;
            break;
        case DL_DT_RELAENT:
            if (dyn.d_val != DL_RELA_SIZE) {
                dl_set_err(ctx, "invalid DT_RELAENT size");
                goto fail;
            }
            break;
        case DL_DT_JMPREL:
            mod->jmprel_vaddr = dyn.d_val;
            mod->has_jmprel = true;
            break;
        case DL_DT_PLTRELSZ:
            mod->pltrelsz = dyn.d_val;
            has_pltrelsz = true;
            break;
        case DL_DT_PLTREL:
            if (dyn.d_val != (uint64_t)DL_DT_RELA) {
                dl_set_err(ctx, "unsupported DT_PLTREL (require DT_RELA)");
                goto fail;
            }
            break;
        case DL_DT_INIT:
            init_vaddr = dyn.d_val;
            break;
        case DL_DT_FINI:
            fini_vaddr = dyn.d_val;
            break;
        case DL_DT_SONAME:
            soname_off = dyn.d_val;
            has_soname = true;
            break;
        case DL_DT_INIT_ARRAY:
            mod->init_array_vaddr = dyn.d_val;
            mod->has_init_array = true;
            break;
        case DL_DT_INIT_ARRAYSZ:
            mod->init_arraysz = dyn.d_val;
            has_init_arraysz = true;
            break;
        case DL_DT_FINI_ARRAY:
            mod->fini_array_vaddr = dyn.d_val;
            mod->has_fini_array = true;
            break;
        case DL_DT_FINI_ARRAYSZ:
            mod->fini_arraysz = dyn.d_val;
            has_fini_arraysz = true;
            break;
        default:
            break;
        }
    }

    (void)ctx->ops.close_lib(ctx->ops.ctx, file_handle);
    file_open = false;

    /* Validate dynamic tables lie within loaded segments. */
    if (mod->has_strtab) {
        if (!mod->has_strsz) {
            dl_set_err(ctx, "missing DT_STRSZ for DT_STRTAB");
            goto fail;
        }
        if (mod->strsz > 0U &&
            dl_find_seg_const(mod, mod->strtab_vaddr, mod->strsz, NULL) == NULL) {
            dl_set_err(ctx, "DT_STRTAB range out of loaded segment bounds");
            goto fail;
        }
    }
    if (!dl_compute_sym_count(ctx, mod)) {
        dl_set_err(ctx, "invalid DT_SYMTAB or hash table bounds");
        goto fail;
    }
    if (has_soname) {
        if (dl_read_dyn_str(ctx, mod, soname_off,
                            mod->soname, sizeof(mod->soname)) != 0) {
            dl_set_err(ctx, "DT_SONAME name out of DT_STRTAB bounds");
            goto fail;
        }
    }
    if (mod->has_rela && !has_relasz) {
        dl_set_err(ctx, "missing DT_RELASZ for DT_RELA");
        goto fail;
    }
    if (mod->has_jmprel && !has_pltrelsz) {
        dl_set_err(ctx, "missing DT_PLTRELSZ for DT_JMPREL");
        goto fail;
    }
    if (mod->has_init_array) {
        if (!has_init_arraysz || (mod->init_arraysz % 8ULL) != 0ULL) {
            dl_set_err(ctx, "invalid DT_INIT_ARRAY size");
            goto fail;
        }
        if (mod->init_arraysz > 0ULL &&
            dl_find_seg_const(mod, mod->init_array_vaddr, mod->init_arraysz, NULL) == NULL) {
            dl_set_err(ctx, "DT_INIT_ARRAY out of loaded segment bounds");
            goto fail;
        }
    }
    if (mod->has_fini_array) {
        if (!has_fini_arraysz || (mod->fini_arraysz % 8ULL) != 0ULL) {
            dl_set_err(ctx, "invalid DT_FINI_ARRAY size");
            goto fail;
        }
        if (mod->fini_arraysz > 0ULL &&
            dl_find_seg_const(mod, mod->fini_array_vaddr, mod->fini_arraysz, NULL) == NULL) {
            dl_set_err(ctx, "DT_FINI_ARRAY out of loaded segment bounds");
            goto fail;
        }
    }
    if (mod->has_tls && mod->tls_filesz > 0ULL &&
        dl_find_seg_const(mod, mod->tls_vaddr, mod->tls_filesz, NULL) == NULL) {
        dl_set_err(ctx, "PT_TLS initialized data out of loaded segment bounds");
        goto fail;
    }

    if (init_vaddr != 0U) {
        const rbt_dl_seg_t *iseg = dl_find_seg_const(mod, init_vaddr, 1ULL, NULL);
        if (iseg == NULL || !iseg->is_code) {
            dl_set_err(ctx, "DT_INIT does not point into an RX code segment");
            goto fail;
        }
        if (!dl_vaddr_to_mapped(mod, init_vaddr, 1ULL, &mod->init_va)) {
            dl_set_err(ctx, "DT_INIT mapping failed");
            goto fail;
        }
    }
    if (fini_vaddr != 0U) {
        const rbt_dl_seg_t *fseg = dl_find_seg_const(mod, fini_vaddr, 1ULL, NULL);
        if (fseg == NULL || !fseg->is_code) {
            dl_set_err(ctx, "DT_FINI does not point into an RX code segment");
            goto fail;
        }
        if (!dl_vaddr_to_mapped(mod, fini_vaddr, 1ULL, &mod->fini_va)) {
            dl_set_err(ctx, "DT_FINI mapping failed");
            goto fail;
        }
    }

    /* Copy DT_NEEDED names and recursively load dependencies. */
    char needed_names[RBT_DL_MAX_NEEDED][RBT_DL_NAME_MAX];
    for (uint32_t i = 0U; i < needed_count; i++) {
        if (dl_read_dyn_str(ctx, mod, needed_offs[i],
                            needed_names[i], sizeof(needed_names[i])) != 0) {
            dl_set_err(ctx, "DT_NEEDED name out of DT_STRTAB bounds");
            goto fail;
        }
    }

    ctx->load_depth++;
    for (uint32_t i = 0U; i < needed_count; i++) {
        if (ctx->ops.is_builtin_soname != NULL &&
            ctx->ops.is_builtin_soname(ctx->ops.ctx, needed_names[i])) {
            continue;
        }
        rbt_dl_handle_t dep = rbt_dl_open(ctx, needed_names[i]);
        if (dep == NULL) {
            ctx->load_depth--;
            goto fail;
        }
        mod->deps[mod->dep_count++] = dl_mod_index(ctx, dep);
    }
    ctx->load_depth--;

    /* Apply relocations BEFORE sealing code segments. */
    if (mod->has_rela && mod->relasz > 0U) {
        if (dl_apply_rela_table(ctx, mod, slot_idx, mod->rela_vaddr, mod->relasz) != 0) {
            goto fail;
        }
    }
    if (mod->has_jmprel && mod->pltrelsz > 0U) {
        if (dl_apply_rela_table(ctx, mod, slot_idx, mod->jmprel_vaddr, mod->pltrelsz) != 0) {
            goto fail;
        }
    }

    /* Seal every executable DualCodeWx segment to immutable CodeRx, and
     * drop write permission on pure PF_R segments while keeping them NX. */
    for (uint32_t i = 0U; i < mod->seg_count; i++) {
        rbt_dl_seg_t *seg = &mod->segs[i];
        if (dl_seg_uses_dual(seg)) {
            if (ctx->ops.seal_code_rx(ctx->ops.ctx, seg->region_id) != 0) {
                dl_set_err(ctx, "seal_code_rx failed");
                goto fail;
            }
            seg->sealed = true;
        } else if (seg->is_ro && !seg->is_code && ctx->ops.protect_ro != NULL) {
            if (ctx->ops.protect_ro(ctx->ops.ctx, seg->mapped_va, seg->page_count) != 0) {
                dl_set_err(ctx, "protect_ro failed");
                goto fail;
            }
        }
    }

    mod->state = RBT_DL_MOD_LOADED;
    mod->refcount = 1U;
    ctx->mods_added++;

    if (mod->init_va != 0U && ctx->ops.invoke_init != NULL) {
        ctx->ops.invoke_init(ctx->ops.ctx, mod->init_va);
    }
    if (mod->has_init_array && mod->init_arraysz > 0ULL && ctx->ops.invoke_init != NULL) {
        uint64_t count = mod->init_arraysz / 8ULL;
        for (uint64_t i = 0U; i < count; i++) {
            uint8_t raw[8];
            if (dl_read_vaddr(ctx, mod, mod->init_array_vaddr + i * 8ULL, raw, sizeof(raw)) != 0) {
                break;
            }
            uint64_t fn_va = dl_get_u64(raw);
            if (fn_va == 0ULL || fn_va == UINT64_MAX) {
                continue;
            }
            bool in_code = false;
            for (uint32_t s = 0U; s < mod->seg_count; s++) {
                const rbt_dl_seg_t *seg = &mod->segs[s];
                if (seg->is_code && seg->allocated &&
                    fn_va >= seg->mapped_va &&
                    fn_va < seg->mapped_va + seg->page_count * (uint64_t)RBT_DL_PAGE_SIZE) {
                    in_code = true;
                    break;
                }
            }
            if (in_code) {
                ctx->ops.invoke_init(ctx->ops.ctx, fn_va);
            }
        }
    }
    return mod;

fail:
    if (file_open) {
        (void)ctx->ops.close_lib(ctx->ops.ctx, file_handle);
    }
    dl_release_mod_resources(ctx, mod, true);
    return NULL;
}

void *rbt_dl_sym(rbt_dl_ctx_t *ctx, rbt_dl_handle_t handle, const char *symbol) {
    if (ctx == NULL) {
        return NULL;
    }
    dl_err_clear(ctx);
    int32_t idx = dl_mod_index(ctx, handle);
    if (idx < 0 || ctx->mods[idx].state != RBT_DL_MOD_LOADED) {
        dl_set_err(ctx, "invalid library handle");
        return NULL;
    }
    if (symbol == NULL || symbol[0] == '\0') {
        dl_set_err(ctx, "invalid symbol name");
        return NULL;
    }

    uint32_t visited = 0U;
    uint64_t addr = 0U;
    if (!dl_lookup_in_deps(ctx, idx, symbol, &visited, true, &addr)) {
        dl_set_err2(ctx, "symbol not found: ", symbol);
        return NULL;
    }
    return (void *)(uintptr_t)addr;
}

int rbt_dl_close(rbt_dl_ctx_t *ctx, rbt_dl_handle_t handle) {
    if (ctx == NULL) {
        return RBT_DL_ERR_INVAL;
    }
    int32_t idx = dl_mod_index(ctx, handle);
    if (idx < 0) {
        dl_set_err(ctx, "invalid library handle");
        return RBT_DL_ERR_INVAL;
    }
    rbt_dl_mod_t *mod = &ctx->mods[idx];
    if (mod->state != RBT_DL_MOD_LOADED || mod->refcount == 0U) {
        dl_set_err(ctx, "library handle not loaded");
        return RBT_DL_ERR_INVAL;
    }
    mod->refcount--;
    if (mod->refcount > 0U) {
        return RBT_DL_OK;
    }

    mod->state = RBT_DL_MOD_CLOSING;
    if (mod->has_fini_array && mod->fini_arraysz > 0ULL && ctx->ops.invoke_fini != NULL) {
        uint64_t count = mod->fini_arraysz / 8ULL;
        for (uint64_t i = count; i > 0U; i--) {
            uint8_t raw[8];
            if (dl_read_vaddr(ctx, mod, mod->fini_array_vaddr + (i - 1U) * 8ULL,
                              raw, sizeof(raw)) != 0) {
                break;
            }
            uint64_t fn_va = dl_get_u64(raw);
            if (fn_va == 0ULL || fn_va == UINT64_MAX) {
                continue;
            }
            bool in_code = false;
            for (uint32_t s = 0U; s < mod->seg_count; s++) {
                const rbt_dl_seg_t *seg = &mod->segs[s];
                if (seg->is_code && seg->allocated &&
                    fn_va >= seg->mapped_va &&
                    fn_va < seg->mapped_va + seg->page_count * (uint64_t)RBT_DL_PAGE_SIZE) {
                    in_code = true;
                    break;
                }
            }
            if (in_code) {
                ctx->ops.invoke_fini(ctx->ops.ctx, fn_va);
            }
        }
    }
    if (mod->fini_va != 0U && ctx->ops.invoke_fini != NULL) {
        ctx->ops.invoke_fini(ctx->ops.ctx, mod->fini_va);
    }
    ctx->mods_removed++;
    dl_release_mod_resources(ctx, mod, true);
    return RBT_DL_OK;
}

int rbt_dl_iterate_phdr(const rbt_dl_ctx_t *ctx,
                        rbt_dl_phdr_cb_t callback,
                        void *data) {
    if (ctx == NULL || callback == NULL) {
        return 0;
    }
    for (uint32_t i = 0U; i < RBT_DL_MAX_MODS; i++) {
        const rbt_dl_mod_t *mod = &ctx->mods[i];
        if (mod->state != RBT_DL_MOD_LOADED) {
            continue;
        }
        rbt_dl_phdr_info_t info;
        dl_memset(&info, 0U, sizeof(info));
        info.dlpi_addr = mod->load_bias;
        info.dlpi_name = mod->name;
        info.dlpi_phnum = mod->phnum;
        info.dlpi_adds = ctx->mods_added;
        info.dlpi_subs = ctx->mods_removed;
        if (mod->phdr_vaddr != 0ULL && mod->phnum > 0U && mod->phentsize > 0U) {
            uint64_t phdr_mapped = 0ULL;
            uint64_t ph_bytes = (uint64_t)mod->phnum * (uint64_t)mod->phentsize;
            if (dl_vaddr_to_mapped(mod, mod->phdr_vaddr, ph_bytes, &phdr_mapped)) {
                info.dlpi_phdr = (const void *)(uintptr_t)phdr_mapped;
            }
        }
        if (mod->has_tls) {
            info.dlpi_tls_modid = mod->tls_modid;
            if (mod->tls_filesz > 0ULL) {
                uint64_t tls_mapped = 0ULL;
                if (dl_vaddr_to_mapped(mod, mod->tls_vaddr, mod->tls_filesz, &tls_mapped)) {
                    info.dlpi_tls_data = (void *)(uintptr_t)tls_mapped;
                }
            }
        }
        int rc = callback(&info, sizeof(info), data);
        if (rc != 0) {
            return rc;
        }
    }
    return 0;
}

const rbt_dl_mod_t *rbt_dl_find_tls_mod(const rbt_dl_ctx_t *ctx,
                                        uint64_t modid) {
    if (ctx == NULL || modid == 0ULL) {
        return NULL;
    }
    for (uint32_t i = 0U; i < RBT_DL_MAX_MODS; i++) {
        const rbt_dl_mod_t *mod = &ctx->mods[i];
        if (mod->state == RBT_DL_MOD_LOADED && mod->has_tls && mod->tls_modid == modid) {
            return mod;
        }
    }
    return NULL;
}

int rbt_dl_read_mod_vaddr(const rbt_dl_ctx_t *ctx,
                          const rbt_dl_mod_t *mod,
                          uint64_t vaddr,
                          void *dst,
                          size_t len) {
    if (ctx == NULL || mod == NULL || (len > 0U && dst == NULL)) {
        return RBT_DL_ERR_INVAL;
    }
    return dl_read_vaddr(ctx, mod, vaddr, dst, len);
}
