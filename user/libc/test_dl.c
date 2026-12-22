/* Standalone host test suite for user/libc/rbt_dl.{h,c}. */
#include "rbt_dl.h"

#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ELF64 builder constants */
#define T_EI_CLASS         4U
#define T_EI_DATA          5U
#define T_EI_VERSION       6U
#define T_ELFCLASS64       2U
#define T_ELFDATA2LSB      1U
#define T_EV_CURRENT       1U
#define T_ET_EXEC          2U
#define T_ET_DYN           3U
#define T_EM_X86_64        62U
#define T_EM_AARCH64       183U

#define T_PT_LOAD          1U
#define T_PT_DYNAMIC       2U

#define T_PF_X             1U
#define T_PF_W             2U
#define T_PF_R             4U

#define T_DT_NULL          0LL
#define T_DT_NEEDED        1LL
#define T_DT_PLTRELSZ      2LL
#define T_DT_HASH          4LL
#define T_DT_STRTAB        5LL
#define T_DT_SYMTAB        6LL
#define T_DT_RELA          7LL
#define T_DT_RELASZ        8LL
#define T_DT_RELAENT       9LL
#define T_DT_STRSZ         10LL
#define T_DT_SYMENT        11LL
#define T_DT_INIT          12LL
#define T_DT_FINI          13LL
#define T_DT_PLTREL        20LL
#define T_DT_JMPREL        23LL
#define T_DT_GNU_HASH      0x6ffffef5LL

#define T_SHN_UNDEF        0U
#define T_SHN_TEXT         1U
#define T_SHN_DATA         2U

#define T_STB_GLOBAL       1U
#define T_STB_WEAK         2U
#define T_STT_FUNC         2U
#define T_STT_OBJECT       1U

#define T_R_X86_64_64        1U
#define T_R_X86_64_GLOB_DAT  6U
#define T_R_X86_64_JUMP_SLOT 7U
#define T_R_X86_64_RELATIVE  8U
#define T_R_X86_64_PC32      2U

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

static uint32_t t_gnu_hash(const char *s) {
    uint32_t h = 5381U;
    for (const unsigned char *p = (const unsigned char *)s; *p != 0U; p++) {
        h = (h << 5U) + h + (uint32_t)(*p);
    }
    return h;
}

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

static void emit_ehdr(uint8_t *buf, uint16_t e_type, uint16_t e_machine,
                      uint64_t e_phoff, uint16_t e_phnum) {
    memset(buf, 0, 64U);
    buf[0] = 0x7fU; buf[1] = 'E'; buf[2] = 'L'; buf[3] = 'F';
    buf[T_EI_CLASS] = T_ELFCLASS64;
    buf[T_EI_DATA] = T_ELFDATA2LSB;
    buf[T_EI_VERSION] = T_EV_CURRENT;
    put16(buf + 16U, e_type);
    put16(buf + 18U, e_machine);
    put32(buf + 20U, T_EV_CURRENT);
    put64(buf + 32U, e_phoff);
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

static void emit_sym(uint8_t *buf, uint32_t st_name, uint8_t bind, uint8_t type,
                     uint16_t shndx, uint64_t value, uint64_t size) {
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

/* --- Mock capability-backed library & W^X memory environment --- */

#define MAX_MOCK_LIBS   16U
#define MAX_MOCK_CODE   32U
#define MAX_MOCK_DATA   32U

typedef struct mock_lib {
    const char *soname;
    const uint8_t *data;
    size_t size;
} mock_lib_t;

typedef struct mock_code_reg {
    bool active;
    bool sealed;
    bool freed;
    uint64_t region_id;
    uint64_t rx_va;
    uint64_t size;
    uint8_t *buf;
    int writes_before_seal;
    int writes_after_seal;
} mock_code_reg_t;

typedef struct mock_data_reg {
    bool active;
    bool freed;
    uint64_t va;
    uint64_t page_count;
    uint64_t size;
    uint8_t *buf;
} mock_data_reg_t;

typedef struct mock_env {
    mock_lib_t libs[MAX_MOCK_LIBS];
    size_t lib_count;

    mock_code_reg_t code[MAX_MOCK_CODE];
    size_t code_count;
    uint64_t next_rid;
    uint64_t next_rx_va;

    mock_data_reg_t data[MAX_MOCK_DATA];
    size_t data_count;
    uint64_t next_rw_va;

    bool direct_data_mode; /* test NULL read_data/write_data */
    int open_count;
    int close_count;
    int seal_count;
    int free_code_count;
    int free_data_count;
    int init_count;
    int fini_count;
    uint64_t last_init_va;
    uint64_t last_fini_va;
    bool init_saw_sealed;
} mock_env_t;

static void mock_env_init(mock_env_t *e) {
    memset(e, 0, sizeof(*e));
    e->next_rid = 100ULL;
    e->next_rx_va = 0x40000000ULL;
    e->next_rw_va = 0x50000000ULL;
}

static void mock_env_destroy(mock_env_t *e) {
    for (size_t i = 0; i < e->code_count; i++) {
        free(e->code[i].buf);
    }
    for (size_t i = 0; i < e->data_count; i++) {
        free(e->data[i].buf);
    }
}

static void mock_env_add_lib(mock_env_t *e, const char *name,
                             const uint8_t *data, size_t size) {
    assert(e->lib_count < MAX_MOCK_LIBS);
    e->libs[e->lib_count].soname = name;
    e->libs[e->lib_count].data = data;
    e->libs[e->lib_count].size = size;
    e->lib_count++;
}

static int mock_open_lib(void *ctx, const char *soname,
                         uint64_t *out_size, uint64_t *out_handle) {
    mock_env_t *e = (mock_env_t *)ctx;
    for (size_t i = 0; i < e->lib_count; i++) {
        if (strcmp(e->libs[i].soname, soname) == 0) {
            *out_size = (uint64_t)e->libs[i].size;
            *out_handle = (uint64_t)(i + 1U);
            e->open_count++;
            return 0;
        }
    }
    return -2;
}

static int mock_read_lib(void *ctx, uint64_t handle, uint64_t offset,
                         void *dst, size_t len) {
    mock_env_t *e = (mock_env_t *)ctx;
    if (handle == 0U || handle > e->lib_count) {
        return -22;
    }
    const mock_lib_t *l = &e->libs[handle - 1U];
    if (offset > l->size || len > l->size - offset) {
        return -22;
    }
    memcpy(dst, l->data + offset, len);
    return 0;
}

static int mock_close_lib(void *ctx, uint64_t handle) {
    mock_env_t *e = (mock_env_t *)ctx;
    assert(handle > 0U && handle <= e->lib_count);
    e->close_count++;
    return 0;
}

static mock_code_reg_t *find_code(mock_env_t *e, uint64_t rid) {
    for (size_t i = 0; i < e->code_count; i++) {
        if (e->code[i].region_id == rid) {
            return &e->code[i];
        }
    }
    return NULL;
}

static mock_data_reg_t *find_data(mock_env_t *e, uint64_t va) {
    for (size_t i = 0; i < e->data_count; i++) {
        if (e->data[i].va == va) {
            return &e->data[i];
        }
    }
    return NULL;
}

static int mock_alloc_dual_code(void *ctx, uint64_t page_count,
                                uint64_t *out_rid, uint64_t *out_rx_va) {
    mock_env_t *e = (mock_env_t *)ctx;
    assert(e->code_count < MAX_MOCK_CODE);
    uint64_t sz = page_count * RBT_DL_PAGE_SIZE;
    mock_code_reg_t *r = &e->code[e->code_count++];
    memset(r, 0, sizeof(*r));
    r->active = true;
    r->region_id = e->next_rid++;
    r->rx_va = e->next_rx_va;
    e->next_rx_va += sz + 0x10000ULL;
    r->size = sz;
    r->buf = (uint8_t *)calloc(1U, (size_t)sz);
    assert(r->buf != NULL);
    *out_rid = r->region_id;
    *out_rx_va = r->rx_va;
    return 0;
}

static int mock_write_dual_code(void *ctx, uint64_t rid, uint64_t offset,
                                const void *src, size_t len) {
    mock_env_t *e = (mock_env_t *)ctx;
    mock_code_reg_t *r = find_code(e, rid);
    assert(r != NULL && r->active && !r->freed);
    if (r->sealed) {
        r->writes_after_seal++;
        return -13; /* EACCES: immutable CodeRx! */
    }
    assert(offset <= r->size && len <= r->size - offset);
    memcpy(r->buf + offset, src, len);
    r->writes_before_seal++;
    return 0;
}

static int mock_read_code(void *ctx, uint64_t rid, uint64_t offset,
                          void *dst, size_t len) {
    mock_env_t *e = (mock_env_t *)ctx;
    mock_code_reg_t *r = find_code(e, rid);
    assert(r != NULL && r->active && !r->freed);
    assert(offset <= r->size && len <= r->size - offset);
    memcpy(dst, r->buf + offset, len);
    return 0;
}

static int mock_seal_code_rx(void *ctx, uint64_t rid) {
    mock_env_t *e = (mock_env_t *)ctx;
    mock_code_reg_t *r = find_code(e, rid);
    assert(r != NULL && r->active && !r->freed && !r->sealed);
    r->sealed = true;
    e->seal_count++;
    return 0;
}

static int mock_free_dual_code(void *ctx, uint64_t rid) {
    mock_env_t *e = (mock_env_t *)ctx;
    mock_code_reg_t *r = find_code(e, rid);
    assert(r != NULL && r->active && !r->freed);
    /* STRICT W^X invariant: sealed CodeRx regions must NEVER be freed! */
    assert(!r->sealed);
    r->freed = true;
    r->active = false;
    e->free_code_count++;
    return 0;
}

static int mock_alloc_data(void *ctx, uint64_t page_count, uint64_t *out_va) {
    mock_env_t *e = (mock_env_t *)ctx;
    assert(e->data_count < MAX_MOCK_DATA);
    uint64_t sz = page_count * RBT_DL_PAGE_SIZE;
    mock_data_reg_t *r = &e->data[e->data_count++];
    memset(r, 0, sizeof(*r));
    r->active = true;
    r->page_count = page_count;
    r->size = sz;
    r->buf = (uint8_t *)calloc(1U, (size_t)sz);
    assert(r->buf != NULL);
    if (e->direct_data_mode) {
        r->va = (uint64_t)(uintptr_t)r->buf;
    } else {
        r->va = e->next_rw_va;
        e->next_rw_va += sz + 0x10000ULL;
    }
    *out_va = r->va;
    return 0;
}

static int mock_free_data(void *ctx, uint64_t va, uint64_t page_count) {
    mock_env_t *e = (mock_env_t *)ctx;
    mock_data_reg_t *r = find_data(e, va);
    assert(r != NULL && r->active && !r->freed);
    assert(r->page_count == page_count);
    r->freed = true;
    r->active = false;
    e->free_data_count++;
    return 0;
}

static int mock_write_data(void *ctx, uint64_t va, uint64_t offset,
                           const void *src, size_t len) {
    mock_env_t *e = (mock_env_t *)ctx;
    mock_data_reg_t *r = find_data(e, va);
    assert(r != NULL && r->active && !r->freed);
    assert(offset <= r->size && len <= r->size - offset);
    memcpy(r->buf + offset, src, len);
    return 0;
}

static int mock_read_data(void *ctx, uint64_t va, uint64_t offset,
                          void *dst, size_t len) {
    mock_env_t *e = (mock_env_t *)ctx;
    mock_data_reg_t *r = find_data(e, va);
    assert(r != NULL && r->active && !r->freed);
    assert(offset <= r->size && len <= r->size - offset);
    memcpy(dst, r->buf + offset, len);
    return 0;
}

static void mock_invoke_init(void *ctx, uint64_t va) {
    mock_env_t *e = (mock_env_t *)ctx;
    e->init_count++;
    e->last_init_va = va;
    /* Verify code region containing init VA is ALREADY sealed! */
    bool found_sealed = false;
    for (size_t i = 0; i < e->code_count; i++) {
        if (va >= e->code[i].rx_va && va < e->code[i].rx_va + e->code[i].size) {
            found_sealed = e->code[i].sealed;
        }
    }
    e->init_saw_sealed = found_sealed;
}

static void mock_invoke_fini(void *ctx, uint64_t va) {
    mock_env_t *e = (mock_env_t *)ctx;
    e->fini_count++;
    e->last_fini_va = va;
}

static rbt_dl_ops_t make_ops(mock_env_t *e) {
    rbt_dl_ops_t ops;
    memset(&ops, 0, sizeof(ops));
    ops.ctx = e;
    ops.open_lib = mock_open_lib;
    ops.read_lib = mock_read_lib;
    ops.close_lib = mock_close_lib;
    ops.alloc_dual_code = mock_alloc_dual_code;
    ops.write_dual_code = mock_write_dual_code;
    ops.read_code = mock_read_code;
    ops.seal_code_rx = mock_seal_code_rx;
    ops.free_dual_code = mock_free_dual_code;
    ops.alloc_data = mock_alloc_data;
    ops.free_data = mock_free_data;
    if (!e->direct_data_mode) {
        ops.write_data = mock_write_data;
        ops.read_data = mock_read_data;
    }
    ops.invoke_init = mock_invoke_init;
    ops.invoke_fini = mock_invoke_fini;
    return ops;
}

/* Helper to build a standard 3-page ELF64 ET_DYN image:
 *   Page 0 (file 0x0000): ELF header + 3 phdrs (RX, RW, DYNAMIC)
 *   Page 1 (file 0x1000, vaddr 0x0000, PF_R|PF_X): code, dynstr, dynsym, hash, rela, jmprel
 *   Page 2 (file 0x2000, vaddr 0x1000, PF_R|PF_W): dynamic + writable GOT/data slots
 */
#define IMG_SIZE         (3U * 4096U)
#define RX_FILE_OFF      0x1000U
#define RX_VADDR         0x0000U
#define RW_FILE_OFF      0x2000U
#define RW_VADDR         0x1000U

#define OFF_CODE_INIT    0x0010U
#define OFF_CODE_FINI    0x0020U
#define OFF_CODE_FUNC    0x0040U
#define OFF_STRTAB       0x0100U
#define OFF_SYMTAB       0x0200U
#define OFF_HASH         0x0400U
#define OFF_RELA         0x0500U
#define OFF_JMPREL       0x0600U

#define OFF_DYN          0x0000U
#define OFF_SLOT_REL     0x0100U
#define OFF_SLOT_GLOB    0x0108U
#define OFF_SLOT_ABS64   0x0110U
#define OFF_SLOT_JMP     0x0118U
#define OFF_SLOT_WEAK    0x0120U
#define OFF_SLOT_ABSNEG  0x0128U

typedef enum hash_mode {
    HASH_SYSV = 0,
    HASH_GNU  = 1,
    HASH_NONE = 2
} hash_mode_t;

typedef struct elf_spec {
    const char *needed;
    const char *export_sym;
    uint64_t    export_val;
    const char *import_sym;       /* resolved from DT_NEEDED */
    const char *host_sym;         /* resolved from host_syms */
    const char *weak_sym;         /* unresolved weak symbol */
    bool        bad_reloc_off;
    bool        reloc_to_ro;
    bool        bad_reloc_type;
    bool        bad_init_va;
    hash_mode_t hash_mode;
    bool        include_relocs;
} elf_spec_t;

static void build_elf(uint8_t *img, const elf_spec_t *sp) {
    memset(img, 0, IMG_SIZE);
    uint8_t *rx = img + RX_FILE_OFF;
    uint8_t *rw = img + RW_FILE_OFF;

    /* Fake machine code bytes inside RX segment */
    rx[OFF_CODE_INIT] = 0xc3U; /* ret */
    rx[OFF_CODE_FINI] = 0xc3U; /* ret */
    rx[OFF_CODE_FUNC] = 0xb8U; rx[OFF_CODE_FUNC + 1U] = 0x2aU; /* mov eax, 42 */

    /* Build .dynstr */
    uint32_t str_pos = 1U;
    uint32_t off_needed = 0U, off_export = 0U, off_import = 0U;
    uint32_t off_host = 0U, off_weak = 0U;

    if (sp->needed != NULL) {
        off_needed = str_pos;
        size_t n = strlen(sp->needed) + 1U;
        memcpy(rx + OFF_STRTAB + str_pos, sp->needed, n);
        str_pos += (uint32_t)n;
    }
    if (sp->export_sym != NULL) {
        off_export = str_pos;
        size_t n = strlen(sp->export_sym) + 1U;
        memcpy(rx + OFF_STRTAB + str_pos, sp->export_sym, n);
        str_pos += (uint32_t)n;
    }
    if (sp->import_sym != NULL) {
        off_import = str_pos;
        size_t n = strlen(sp->import_sym) + 1U;
        memcpy(rx + OFF_STRTAB + str_pos, sp->import_sym, n);
        str_pos += (uint32_t)n;
    }
    if (sp->host_sym != NULL) {
        off_host = str_pos;
        size_t n = strlen(sp->host_sym) + 1U;
        memcpy(rx + OFF_STRTAB + str_pos, sp->host_sym, n);
        str_pos += (uint32_t)n;
    }
    if (sp->weak_sym != NULL) {
        off_weak = str_pos;
        size_t n = strlen(sp->weak_sym) + 1U;
        memcpy(rx + OFF_STRTAB + str_pos, sp->weak_sym, n);
        str_pos += (uint32_t)n;
    }

    /* Build .dynsym: [0]=UNDEF, [1]=export, [2]=import, [3]=host, [4]=weak */
    uint32_t sym_count = 1U;
    uint32_t idx_export = 0U, idx_import = 0U, idx_host = 0U, idx_weak = 0U;
    if (sp->export_sym != NULL) {
        idx_export = sym_count++;
        emit_sym(rx + OFF_SYMTAB + idx_export * 24U, off_export,
                 T_STB_GLOBAL, T_STT_FUNC, T_SHN_TEXT, sp->export_val, 16U);
    }
    if (sp->import_sym != NULL) {
        idx_import = sym_count++;
        emit_sym(rx + OFF_SYMTAB + idx_import * 24U, off_import,
                 T_STB_GLOBAL, T_STT_FUNC, T_SHN_UNDEF, 0U, 0U);
    }
    if (sp->host_sym != NULL) {
        idx_host = sym_count++;
        emit_sym(rx + OFF_SYMTAB + idx_host * 24U, off_host,
                 T_STB_GLOBAL, T_STT_FUNC, T_SHN_UNDEF, 0U, 0U);
    }
    if (sp->weak_sym != NULL) {
        idx_weak = sym_count++;
        emit_sym(rx + OFF_SYMTAB + idx_weak * 24U, off_weak,
                 T_STB_WEAK, T_STT_OBJECT, T_SHN_UNDEF, 0U, 0U);
    }

    /* Build hash table */
    if (sp->hash_mode == HASH_SYSV) {
        uint32_t nbucket = 4U;
        uint32_t nchain = sym_count;
        uint8_t *h = rx + OFF_HASH;
        put32(h + 0U, nbucket);
        put32(h + 4U, nchain);
        uint8_t *buckets = h + 8U;
        uint8_t *chains = buckets + nbucket * 4U;
        if (sp->export_sym != NULL) {
            uint32_t hv = t_sysv_hash(sp->export_sym) % nbucket;
            put32(buckets + hv * 4U, idx_export);
            put32(chains + idx_export * 4U, 0U);
        }
    } else if (sp->hash_mode == HASH_GNU) {
        uint32_t nbuckets = 1U;
        uint32_t symoffset = idx_export > 0U ? idx_export : 1U;
        uint32_t bloom_size = 1U;
        uint32_t bloom_shift = 6U;
        uint8_t *h = rx + OFF_HASH;
        put32(h + 0U, nbuckets);
        put32(h + 4U, symoffset);
        put32(h + 8U, bloom_size);
        put32(h + 12U, bloom_shift);
        if (sp->export_sym != NULL) {
            uint32_t hv = t_gnu_hash(sp->export_sym);
            uint64_t bloom = (1ULL << (hv & 63U)) | (1ULL << ((hv >> bloom_shift) & 63U));
            put64(h + 16U, bloom);
            put32(h + 24U, idx_export);
            put32(h + 28U, hv | 1U); /* end-of-chain marker */
        }
    }

    /* Build .rela.dyn and .rela.plt */
    uint32_t rela_count = 0U;
    uint32_t jmprel_count = 0U;
    if (sp->include_relocs) {
        /* R_X86_64_RELATIVE -> points to OFF_CODE_FUNC inside RX segment */
        uint64_t rel_off = sp->bad_reloc_off ? 0x9000ULL : (RW_VADDR + OFF_SLOT_REL);
        emit_rela(rx + OFF_RELA + rela_count * 24U, rel_off, 0U,
                  sp->bad_reloc_type ? T_R_X86_64_PC32 : T_R_X86_64_RELATIVE,
                  (int64_t)(RX_VADDR + OFF_CODE_FUNC));
        rela_count++;

        if (sp->host_sym != NULL) {
            emit_rela(rx + OFF_RELA + rela_count * 24U, RW_VADDR + OFF_SLOT_GLOB,
                      idx_host, T_R_X86_64_GLOB_DAT, 0);
            rela_count++;
            emit_rela(rx + OFF_RELA + rela_count * 24U, RW_VADDR + OFF_SLOT_ABS64,
                      idx_host, T_R_X86_64_64, 0x10);
            rela_count++;
            emit_rela(rx + OFF_RELA + rela_count * 24U, RW_VADDR + OFF_SLOT_ABSNEG,
                      idx_host, T_R_X86_64_64, -8);
            rela_count++;
        }
        if (sp->weak_sym != NULL) {
            emit_rela(rx + OFF_RELA + rela_count * 24U, RW_VADDR + OFF_SLOT_WEAK,
                      idx_weak, T_R_X86_64_GLOB_DAT, 0);
            rela_count++;
        }
        if (sp->import_sym != NULL) {
            emit_rela(rx + OFF_JMPREL + jmprel_count * 24U, RW_VADDR + OFF_SLOT_JMP,
                      idx_import, T_R_X86_64_JUMP_SLOT, 0);
            jmprel_count++;
        }
    }

    /* Build PT_DYNAMIC inside RW page (except reloc_to_ro test uses PF_R-only segment). */
    uint8_t *d = rw + OFF_DYN;
    size_t dn = 0U;
    if (sp->needed != NULL) {
        emit_dyn(d + dn * 16U, T_DT_NEEDED, off_needed); dn++;
    }
    emit_dyn(d + dn * 16U, T_DT_STRTAB, RX_VADDR + OFF_STRTAB); dn++;
    emit_dyn(d + dn * 16U, T_DT_STRSZ, str_pos); dn++;
    emit_dyn(d + dn * 16U, T_DT_SYMTAB, RX_VADDR + OFF_SYMTAB); dn++;
    emit_dyn(d + dn * 16U, T_DT_SYMENT, 24U); dn++;
    if (sp->hash_mode == HASH_SYSV) {
        emit_dyn(d + dn * 16U, T_DT_HASH, RX_VADDR + OFF_HASH); dn++;
    } else if (sp->hash_mode == HASH_GNU) {
        emit_dyn(d + dn * 16U, T_DT_GNU_HASH, RX_VADDR + OFF_HASH); dn++;
    }
    if (rela_count > 0U) {
        emit_dyn(d + dn * 16U, T_DT_RELA, RX_VADDR + OFF_RELA); dn++;
        emit_dyn(d + dn * 16U, T_DT_RELASZ, rela_count * 24U); dn++;
        emit_dyn(d + dn * 16U, T_DT_RELAENT, 24U); dn++;
    }
    if (jmprel_count > 0U) {
        emit_dyn(d + dn * 16U, T_DT_JMPREL, RX_VADDR + OFF_JMPREL); dn++;
        emit_dyn(d + dn * 16U, T_DT_PLTRELSZ, jmprel_count * 24U); dn++;
        emit_dyn(d + dn * 16U, T_DT_PLTREL, (uint64_t)T_DT_RELA); dn++;
    }
    emit_dyn(d + dn * 16U, T_DT_INIT, sp->bad_init_va ? (RW_VADDR + 0x10U) : (RX_VADDR + OFF_CODE_INIT)); dn++;
    emit_dyn(d + dn * 16U, T_DT_FINI, RX_VADDR + OFF_CODE_FINI); dn++;
    emit_dyn(d + dn * 16U, T_DT_NULL, 0U); dn++;

    /* Emit ELF header + 3 program headers */
    emit_ehdr(img, T_ET_DYN, T_EM_X86_64, 64U, 3U);
    emit_phdr(img + 64U, T_PT_LOAD, T_PF_R | T_PF_X,
              RX_FILE_OFF, RX_VADDR, 0x0800U, 0x0800U, 0x1000U);
    emit_phdr(img + 64U + 56U, T_PT_LOAD,
              sp->reloc_to_ro ? T_PF_R : (T_PF_R | T_PF_W),
              RW_FILE_OFF, RW_VADDR, 0x0200U, 0x0400U, 0x1000U);
    emit_phdr(img + 64U + 112U, T_PT_DYNAMIC, T_PF_R | T_PF_W,
              RW_FILE_OFF + OFF_DYN, RW_VADDR + OFF_DYN, dn * 16U, dn * 16U, 8U);
}

static void test_split_load_relocs_and_sym_modes(void) {
    static uint8_t dep_img[IMG_SIZE];
    static uint8_t app_img[IMG_SIZE];

    elf_spec_t dep_sp = {
        .export_sym = "dep_add",
        .export_val = RX_VADDR + OFF_CODE_FUNC,
        .hash_mode = HASH_SYSV,
        .include_relocs = false
    };
    build_elf(dep_img, &dep_sp);

    elf_spec_t app_sp = {
        .needed = "libdep.so",
        .export_sym = "app_main",
        .export_val = RX_VADDR + OFF_CODE_FUNC,
        .import_sym = "dep_add",
        .host_sym = "pal_log",
        .weak_sym = "opt_hook",
        .hash_mode = HASH_SYSV,
        .include_relocs = true
    };
    build_elf(app_img, &app_sp);

    const uint64_t host_log_addr = 0x70001234ULL;
    const rbt_dl_host_sym_t host_syms[] = {
        { "pal_log", host_log_addr }
    };

    mock_env_t env;
    mock_env_init(&env);
    mock_env_add_lib(&env, "libdep.so", dep_img, sizeof(dep_img));
    mock_env_add_lib(&env, "libapp.so", app_img, sizeof(app_img));
    rbt_dl_ops_t ops = make_ops(&env);

    rbt_dl_ctx_t ctx;
    assert(rbt_dl_init(&ctx, &ops, host_syms, 1U) == RBT_DL_OK);

    rbt_dl_handle_t app = rbt_dl_open(&ctx, "libapp.so");
    assert(app != NULL);
    assert(rbt_dl_error(&ctx) == NULL);

    /* Both RX segments must be sealed, and DT_INIT must observe sealed CodeRx! */
    assert(env.seal_count == 2);
    assert(env.init_count == 2);
    assert(env.init_saw_sealed == true);
    assert(env.code[0].writes_after_seal == 0);
    assert(env.code[1].writes_after_seal == 0);

    /* Verify symbol lookups */
    void *dep_sym = rbt_dl_sym(&ctx, app, "dep_add");
    void *app_sym = rbt_dl_sym(&ctx, app, "app_main");
    assert((uint64_t)(uintptr_t)dep_sym == env.code[1].rx_va + OFF_CODE_FUNC);
    assert((uint64_t)(uintptr_t)app_sym == env.code[0].rx_va + OFF_CODE_FUNC);

    /* Verify missing symbol returns NULL + sets dlerror (cleared on next read). */
    assert(rbt_dl_sym(&ctx, app, "does_not_exist") == NULL);
    const char *err = rbt_dl_error(&ctx);
    assert(err != NULL && strstr(err, "does_not_exist") != NULL);
    assert(rbt_dl_error(&ctx) == NULL);

    /* Verify all 4 relocation types + weak undefined = 0 in app's RW page */
    const uint8_t *rw = env.data[0].buf;
    assert(get64(rw + OFF_SLOT_REL) == env.code[0].rx_va + OFF_CODE_FUNC);
    assert(get64(rw + OFF_SLOT_GLOB) == host_log_addr);
    assert(get64(rw + OFF_SLOT_ABS64) == host_log_addr + 0x10ULL);
    assert(get64(rw + OFF_SLOT_ABSNEG) == host_log_addr - 8ULL);
    assert(get64(rw + OFF_SLOT_JMP) == (uint64_t)(uintptr_t)dep_sym);
    assert(get64(rw + OFF_SLOT_WEAK) == 0ULL);

    /* Verify refcounted close: open libdep.so directly too. */
    rbt_dl_handle_t dep = rbt_dl_open(&ctx, "libdep.so");
    assert(dep != NULL);
    assert(env.open_count == 2); /* reused loaded handle */

    assert(rbt_dl_close(&ctx, app) == RBT_DL_OK);
    assert(env.fini_count == 1);
    assert(env.free_data_count == 1);
    /* libdep.so must still be alive! */
    assert(rbt_dl_sym(&ctx, dep, "dep_add") == dep_sym);

    assert(rbt_dl_close(&ctx, dep) == RBT_DL_OK);
    assert(env.fini_count == 2);
    assert(env.free_data_count == 2);
    /* Sealed CodeRx regions must NEVER be freed on dlclose! */
    assert(env.free_code_count == 0);

    /* Double-close must fail cleanly. */
    assert(rbt_dl_close(&ctx, dep) != RBT_DL_OK);
    assert(rbt_dl_error(&ctx) != NULL);

    mock_env_destroy(&env);

    /* Test DT_GNU_HASH and linear DT_SYMTAB fallback + direct RW data mode. */
    for (int mode = HASH_GNU; mode <= HASH_NONE; mode++) {
        elf_spec_t msp = {
            .export_sym = "sym_mode_fn",
            .export_val = RX_VADDR + OFF_CODE_FUNC,
            .host_sym = "pal_log",
            .hash_mode = (hash_mode_t)mode,
            .include_relocs = true
        };
        build_elf(app_img, &msp);
        mock_env_init(&env);
        env.direct_data_mode = (mode == HASH_NONE);
        mock_env_add_lib(&env, "libmode.so", app_img, sizeof(app_img));
        ops = make_ops(&env);
        assert(rbt_dl_init(&ctx, &ops, host_syms, 1U) == RBT_DL_OK);
        rbt_dl_handle_t h = rbt_dl_open(&ctx, "libmode.so");
        assert(h != NULL);
        assert((uint64_t)(uintptr_t)rbt_dl_sym(&ctx, h, "sym_mode_fn") ==
               env.code[0].rx_va + OFF_CODE_FUNC);
        assert(rbt_dl_sym(&ctx, h, "missing_fn") == NULL);
        assert(rbt_dl_error(&ctx) != NULL);
        assert(rbt_dl_close(&ctx, h) == RBT_DL_OK);
        mock_env_destroy(&env);
    }

    printf("[PASS] split RX/RW load, relocs, DT_HASH/GNU_HASH/linear, direct RW, refcount close\n");
}

static void test_cycles(void) {
    static uint8_t img_a[IMG_SIZE];
    static uint8_t img_b[IMG_SIZE];
    static uint8_t img_self[IMG_SIZE];

    elf_spec_t sa = { .needed = "libb.so", .export_sym = "fa", .export_val = OFF_CODE_FUNC, .hash_mode = HASH_SYSV };
    elf_spec_t sb = { .needed = "liba.so", .export_sym = "fb", .export_val = OFF_CODE_FUNC, .hash_mode = HASH_SYSV };
    elf_spec_t ss = { .needed = "libself.so", .export_sym = "fs", .export_val = OFF_CODE_FUNC, .hash_mode = HASH_SYSV };
    build_elf(img_a, &sa);
    build_elf(img_b, &sb);
    build_elf(img_self, &ss);

    mock_env_t env;
    mock_env_init(&env);
    mock_env_add_lib(&env, "liba.so", img_a, sizeof(img_a));
    mock_env_add_lib(&env, "libb.so", img_b, sizeof(img_b));
    mock_env_add_lib(&env, "libself.so", img_self, sizeof(img_self));
    rbt_dl_ops_t ops = make_ops(&env);

    rbt_dl_ctx_t ctx;
    assert(rbt_dl_init(&ctx, &ops, NULL, 0U) == RBT_DL_OK);

    assert(rbt_dl_open(&ctx, "liba.so") == NULL);
    const char *e1 = rbt_dl_error(&ctx);
    assert(e1 != NULL && strstr(e1, "circular") != NULL);
    /* All unsealed DualCodeWx and RW allocations must have been rolled back. */
    assert(env.seal_count == 0);
    assert(env.free_code_count == (int)env.code_count);
    assert(env.free_data_count == (int)env.data_count);

    assert(rbt_dl_open(&ctx, "libself.so") == NULL);
    const char *e2 = rbt_dl_error(&ctx);
    assert(e2 != NULL && strstr(e2, "circular") != NULL);
    assert(env.seal_count == 0);
    assert(env.free_code_count == (int)env.code_count);
    assert(env.free_data_count == (int)env.data_count);

    mock_env_destroy(&env);
    printf("[PASS] DT_NEEDED mutual & self cycle rejection + clean rollback\n");
}

static void expect_reject(const uint8_t *img, size_t size, const char *label,
                          const char *substr) {
    mock_env_t env;
    mock_env_init(&env);
    mock_env_add_lib(&env, "bad.so", img, size);
    rbt_dl_ops_t ops = make_ops(&env);

    rbt_dl_ctx_t ctx;
    assert(rbt_dl_init(&ctx, &ops, NULL, 0U) == RBT_DL_OK);
    assert(rbt_dl_open(&ctx, "bad.so") == NULL);
    const char *err = rbt_dl_error(&ctx);
    if (err == NULL || (substr != NULL && strstr(err, substr) == NULL)) {
        fprintf(stderr, "FAIL %s: expected error containing '%s', got '%s'\n",
                label, substr ? substr : "(any)", err ? err : "(null)");
        abort();
    }
    assert(env.seal_count == 0);
    assert(env.free_code_count == (int)env.code_count);
    assert(env.free_data_count == (int)env.data_count);
    mock_env_destroy(&env);
}

static void test_security_negatives(void) {
    static uint8_t img[IMG_SIZE];
    elf_spec_t base = {
        .export_sym = "fn",
        .export_val = RX_VADDR + OFF_CODE_FUNC,
        .hash_mode = HASH_SYSV,
        .include_relocs = false
    };

    /* 1. RWX PT_LOAD (PF_W | PF_X) */
    build_elf(img, &base);
    emit_phdr(img + 64U, T_PT_LOAD, T_PF_R | T_PF_W | T_PF_X,
              RX_FILE_OFF, RX_VADDR, 0x0800U, 0x0800U, 0x1000U);
    expect_reject(img, sizeof(img), "RWX PT_LOAD (R|W|X)", "W^X");

    build_elf(img, &base);
    emit_phdr(img + 64U, T_PT_LOAD, T_PF_W | T_PF_X,
              RX_FILE_OFF, RX_VADDR, 0x0800U, 0x0800U, 0x1000U);
    expect_reject(img, sizeof(img), "RWX PT_LOAD (W|X)", "W^X");

    /* 2. p_filesz > p_memsz */
    build_elf(img, &base);
    emit_phdr(img + 64U, T_PT_LOAD, T_PF_R | T_PF_X,
              RX_FILE_OFF, RX_VADDR, 0x0900U, 0x0800U, 0x1000U);
    expect_reject(img, sizeof(img), "p_filesz > p_memsz", "filesz");

    /* 3. Bad magic */
    build_elf(img, &base);
    img[0] = 0x00U;
    expect_reject(img, sizeof(img), "bad magic", "magic");

    /* 4. ELFCLASS32 */
    build_elf(img, &base);
    img[T_EI_CLASS] = 1U;
    expect_reject(img, sizeof(img), "ELFCLASS32", "ELF64");

    /* 5. Big-endian */
    build_elf(img, &base);
    img[T_EI_DATA] = 2U;
    expect_reject(img, sizeof(img), "big-endian", "ELF64");

    /* 6. Non-x86_64 machine */
    build_elf(img, &base);
    put16(img + 18U, T_EM_AARCH64);
    expect_reject(img, sizeof(img), "EM_AARCH64", "EM_X86_64");

    /* 7. Non-ET_DYN type */
    build_elf(img, &base);
    put16(img + 16U, T_ET_EXEC);
    expect_reject(img, sizeof(img), "ET_EXEC", "ET_DYN");

    /* 8. Overflowing p_vaddr + p_memsz */
    build_elf(img, &base);
    emit_phdr(img + 64U + 56U, T_PT_LOAD, T_PF_R | T_PF_W,
              RW_FILE_OFF, 0xfffffffffffff000ULL, 0x0200U, 0x2000ULL, 0x1000U);
    expect_reject(img, sizeof(img), "vaddr+memsz overflow", "overflow");

    /* 9. Overlapping PT_LOAD page ranges (RX and RW sharing page 0) */
    build_elf(img, &base);
    emit_phdr(img + 64U + 56U, T_PT_LOAD, T_PF_R | T_PF_W,
              RW_FILE_OFF, 0x0800U, 0x0200U, 0x0200U, 0U);
    expect_reject(img, sizeof(img), "overlapping PT_LOAD pages", "overlapping");

    /* 10. Out-of-bounds relocation offset */
    elf_spec_t bad_rel = base;
    bad_rel.include_relocs = true;
    bad_rel.bad_reloc_off = true;
    build_elf(img, &bad_rel);
    expect_reject(img, sizeof(img), "OOB relocation offset", "out of loaded segment");

    /* 11. Relocation targeting pure RO segment */
    elf_spec_t ro_rel = base;
    ro_rel.include_relocs = true;
    ro_rel.reloc_to_ro = true;
    build_elf(img, &ro_rel);
    expect_reject(img, sizeof(img), "relocation to RO segment", "non-writable");

    /* 12. Unsupported relocation type */
    elf_spec_t bad_rtype = base;
    bad_rtype.include_relocs = true;
    bad_rtype.bad_reloc_type = true;
    build_elf(img, &bad_rtype);
    expect_reject(img, sizeof(img), "unsupported reloc type", "unsupported");

    /* 13. Unresolved strong symbol */
    elf_spec_t unres = base;
    unres.include_relocs = true;
    unres.host_sym = "missing_host_fn";
    build_elf(img, &unres);
    expect_reject(img, sizeof(img), "unresolved strong symbol", "missing_host_fn");

    /* 14. DT_INIT pointing into RW data segment */
    elf_spec_t bad_init = base;
    bad_init.bad_init_va = true;
    build_elf(img, &bad_init);
    expect_reject(img, sizeof(img), "DT_INIT in RW segment", "RX code");

    /* 15. Missing soname */
    mock_env_t env;
    mock_env_init(&env);
    rbt_dl_ops_t ops = make_ops(&env);
    rbt_dl_ctx_t ctx;
    assert(rbt_dl_init(&ctx, &ops, NULL, 0U) == RBT_DL_OK);
    assert(rbt_dl_open(&ctx, "nonexistent.so") == NULL);
    assert(rbt_dl_error(&ctx) != NULL);
    mock_env_destroy(&env);

    printf("[PASS] all 15 negative security & bounds tests rejected cleanly\n");
}

int main(void) {
    test_split_load_relocs_and_sym_modes();
    test_cycles();
    test_security_negatives();
    printf("ALL rbt_dl TESTS PASSED\n");
    return 0;
}
