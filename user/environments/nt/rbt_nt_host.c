/* Freestanding Ring-3 DirectInProcess Win64 PE32+ Host on RBT-OS.
 *
 * ZERO ntoskrnl.exe, ZERO win32k.sys, ZERO 0x70 supervision traps, ZERO Linux syscalls!
 *
 * Connects our canonical 100% pure-F# `rbt_nt.dll` + code-free RO PE facades
 * directly onto RBT-OS Ring-3 capability channels:
 *   - 35-page `rbt_ring` SPSC channel + `Surface/1` shared BGRA framebuffer (Prism/Sumi + Spine)
 *   - `Packages/1` content-addressed `RPK1` asset bundle (pure-F# `rbt_nt.dll` + target `.exe`)
 *   - Strict hardware W^X PE loading via `rbt_pal_alloc_dual_code` -> `write` -> `seal_rx`
 *   - Native x64 Windows TEB/PEB/TLS via hardware `GS_BASE` (syscall 0x65 op=2 `SetGsBase`)
 *   - Live Prism/Sumi evdev keyboard & mouse events pumped straight into Win32 `rbt_nt.dll`!
 */
#include <stddef.h>
#include <stdint.h>
#include "../../dotnet-pal/rbt_pal.h"

/* External Surface/1 + rbt_ring shim from user/avalonia/rbt_avalonia_shim.c */
extern int rbt_surface_init_ring(uint64_t surface_cap, uint64_t chan_cap, void *ring_base, rbt_pal_surface_info_t *out_info);
extern void *rbt_surface_back_buffer(void);
extern int rbt_surface_present(int32_t x, int32_t y, int32_t w, int32_t h);
extern int rbt_surface_poll_input(int32_t *out_scalar, int32_t *out_mods);
extern int rbt_surface_wait(int32_t timeout_ms);
extern int rbt_surface_set_title(const uint8_t *utf8, int32_t len);
extern void rbt_surface_shutdown(void);

#define RBT_RING_BASE_VA 0x803e000000ULL
#define RPK1_INDEX_HI    0x52504B3149445831ULL
#define RPK1_INDEX_LO    1ULL
#define PAGE_SIZE        4096ULL
#define MAX_ASSETS       256
#define MAX_MODULES      128

/* ---- Minimal freestanding helpers (line-buffered PAL-LOG) ---- */
static char g_logbuf[256];
static size_t g_loglen = 0;

static void log_flush(void) {
    if (g_loglen > 0) {
        (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, g_logbuf, g_loglen);
        g_loglen = 0;
    }
}

static void log_str(const char *s) {
    while (*s) {
        char c = *s++;
        if (c == '\n') {
            log_flush();
        } else {
            if (g_loglen >= sizeof(g_logbuf) - 1) log_flush();
            g_logbuf[g_loglen++] = c;
        }
    }
}

static void log_hex64(uint64_t v) {
    static const char hex[] = "0123456789abcdef";
    char buf[19];
    buf[0] = '0'; buf[1] = 'x';
    for (int i = 0; i < 16; i++) buf[2 + i] = hex[(v >> (60 - i * 4)) & 0xF];
    buf[18] = 0;
    log_str(buf);
}

static void log_dec(int64_t v) {
    char buf[25];
    int pos = 0;
    uint64_t u;
    if (v < 0) { buf[pos++] = '-'; u = (uint64_t)(-v); }
    else { u = (uint64_t)v; }
    char tmp[24];
    int tn = 0;
    do { tmp[tn++] = (char)('0' + (u % 10)); u /= 10; } while (u);
    while (tn > 0) buf[pos++] = tmp[--tn];
    buf[pos] = 0;
    log_str(buf);
}

static void mem_zero(void *dst, size_t n) {
    uint8_t *p = (uint8_t *)dst;
    for (size_t i = 0; i < n; i++) p[i] = 0;
}

static void mem_copy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0; i < n; i++) d[i] = s[i];
}

static int ascii_lower(int c) {
    return (c >= 'A' && c <= 'Z') ? (c + 32) : c;
}

static int str_eq_ci(const char *a, const char *b) {
    size_t i = 0;
    while (a[i] && b[i]) {
        if (ascii_lower((unsigned char)a[i]) != ascii_lower((unsigned char)b[i])) return 0;
        i++;
    }
    return a[i] == 0 && b[i] == 0;
}

static int str_eq(const char *a, const char *b) {
    size_t i = 0;
    while (a[i] && b[i]) {
        if (a[i] != b[i]) return 0;
        i++;
    }
    return a[i] == 0 && b[i] == 0;
}

static uint16_t rd16(const uint8_t *p) {
    return (uint16_t)p[0] | ((uint16_t)p[1] << 8);
}

static uint32_t rd32(const uint8_t *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static uint64_t rd64(const uint8_t *p) {
    return (uint64_t)rd32(p) | ((uint64_t)rd32(p + 4) << 32);
}

static void wr64(uint8_t *p, uint64_t v) {
    for (int i = 0; i < 8; i++) p[i] = (uint8_t)((v >> (i * 8)) & 0xFF);
}

static void wr32(uint8_t *p, uint32_t v) {
    for (int i = 0; i < 4; i++) p[i] = (uint8_t)((v >> (i * 8)) & 0xFF);
}

/* Raw RBT-OS syscall helper (for 0x65 SetGsBase and NtRingZeroSyscall proof) */
static inline int64_t rbt_raw_syscall6(int64_t nr, int64_t a1, int64_t a2, int64_t a3, int64_t a4, int64_t a5, int64_t a6) {
    int64_t ret;
    register int64_t r10 __asm__("r10") = a4;
    register int64_t r8  __asm__("r8")  = a5;
    register int64_t r9  __asm__("r9")  = a6;
    __asm__ volatile(
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a1), "S"(a2), "d"(a3), "r"(r10), "r"(r8), "r"(r9)
        : "rcx", "r11", "memory"
    );
    return ret;
}

/* Raw Windows x64 NT `syscall` (r10=arg1, rdx=arg2, r8=arg3, r9=arg4) */
static inline int64_t nt_raw_syscall(int64_t ssn, int64_t a1, int64_t a2, int64_t a3, int64_t a4) {
    int64_t ret;
    register int64_t r10 __asm__("r10") = a1;
    register int64_t r8  __asm__("r8")  = a3;
    register int64_t r9  __asm__("r9")  = a4;
    __asm__ volatile(
        "syscall"
        : "=a"(ret)
        : "a"(ssn), "r"(r10), "d"(a2), "r"(r8), "r"(r9)
        : "rcx", "r11", "memory"
    );
    return ret;
}

/* ---- RPK1 Asset Catalog ---- */
typedef struct {
    char name[96];
    uint64_t hi;
    uint64_t lo;
    uint64_t size;
} asset_entry_t;

static asset_entry_t g_assets[MAX_ASSETS];
static int g_asset_count = 0;

static uint8_t *load_asset_by_index(int idx, uint64_t *out_size) {
    if (idx < 0 || idx >= g_asset_count) return NULL;
    uint64_t sz = 0;
    int64_t h = rbt_pal_pkg_open_asset(RBT_PAL_PKG_CAP_DEFAULT, g_assets[idx].hi, g_assets[idx].lo, &sz);
    if (h < 0 || sz == 0) return NULL;
    size_t pages = (size_t)((sz + PAGE_SIZE - 1) / PAGE_SIZE);
    uint8_t *buf = (uint8_t *)rbt_pal_alloc_pages(0, pages, RBT_PROT_READWRITE);
    if (!buf) { (void)rbt_pal_pkg_close_asset(h); return NULL; }
    uint64_t off = 0;
    while (off < sz) {
        size_t chunk = (size_t)((sz - off) > (1024 * 1024) ? (1024 * 1024) : (sz - off));
        int64_t got = rbt_pal_pkg_read_asset(h, off, buf + off, chunk);
        if (got <= 0) break;
        off += (uint64_t)got;
    }
    (void)rbt_pal_pkg_close_asset(h);
    if (out_size) *out_size = sz;
    return buf;
}

static int find_asset(const char *name) {
    for (int i = 0; i < g_asset_count; i++) {
        if (str_eq_ci(g_assets[i].name, name)) return i;
    }
    return -1;
}

static int load_rpk_catalog(void) {
    uint64_t sz = 0;
    int64_t h = rbt_pal_pkg_open_asset(RBT_PAL_PKG_CAP_DEFAULT, RPK1_INDEX_HI, RPK1_INDEX_LO, &sz);
    if (h < 0 || sz < 8) return -1;
    size_t pages = (size_t)((sz + PAGE_SIZE - 1) / PAGE_SIZE);
    uint8_t *cat = (uint8_t *)rbt_pal_alloc_pages(0, pages, RBT_PROT_READWRITE);
    if (!cat) { (void)rbt_pal_pkg_close_asset(h); return -1; }
    int64_t got = rbt_pal_pkg_read_asset(h, 0, cat, (size_t)sz);
    (void)rbt_pal_pkg_close_asset(h);
    if (got < 8 || cat[0] != 'R' || cat[1] != 'P' || cat[2] != 'K' || cat[3] != 'I') return -1;
    uint32_t cnt = rd32(cat + 4);
    uint64_t pos = 8;
    for (uint32_t i = 0; i < cnt && g_asset_count < MAX_ASSETS; i++) {
        if (pos + 4 > sz) break;
        uint32_t nlen = rd32(cat + pos); pos += 4;
        if (pos + nlen + 24 > sz) break;
        asset_entry_t *e = &g_assets[g_asset_count++];
        size_t copy_n = nlen < sizeof(e->name) - 1 ? nlen : sizeof(e->name) - 1;
        mem_copy(e->name, cat + pos, copy_n);
        e->name[copy_n] = 0;
        pos += nlen;
        e->hi = rd64(cat + pos);
        e->lo = rd64(cat + pos + 8);
        e->size = rd64(cat + pos + 16);
        pos += 24;
    }
    (void)rbt_pal_free_pages(cat, pages);
    return g_asset_count;
}

/* ---- Loaded PE32+ Module Registry ---- */
typedef struct {
    char name[64];
    uint8_t *base;
    uint32_t image_size;
    uint32_t entry_rva;
    uint32_t exp_rva;
    uint32_t exp_size;
} pe_module_t;

static pe_module_t g_mods[MAX_MODULES];
static int g_mod_count = 0;

static pe_module_t *find_module(const char *name) {
    for (int i = 0; i < g_mod_count; i++) {
        if (str_eq_ci(g_mods[i].name, name)) return &g_mods[i];
    }
    /* Try adding .dll suffix */
    char with_dll[72];
    size_t n = 0;
    while (name[n] && n < 60) { with_dll[n] = name[n]; n++; }
    with_dll[n] = '.'; with_dll[n+1] = 'd'; with_dll[n+2] = 'l'; with_dll[n+3] = 'l'; with_dll[n+4] = 0;
    for (int i = 0; i < g_mod_count; i++) {
        if (str_eq_ci(g_mods[i].name, with_dll)) return &g_mods[i];
    }
    return NULL;
}

/* Forward decl */
static uint64_t resolve_export(pe_module_t *mod, const char *sym_name, uint16_t ordinal, int by_ordinal, int depth);

/* Win64 MS-ABI stub for rbt_host_pal.dll fallback symbols (rarely called since RBT native backend is bound) */
static int64_t __attribute__((ms_abi)) host_pal_stub0(void) { return 0; }
static int64_t __attribute__((ms_abi)) host_pal_get_tid(void) { return 1001; }
static int64_t __attribute__((ms_abi)) host_pal_get_tick(void) { return (int64_t)rbt_pal_clock_tick_ms(); }
static int64_t __attribute__((ms_abi)) host_pal_qpf(int64_t out_ptr) {
    if (out_ptr) wr64((uint8_t *)(uintptr_t)out_ptr, 10000000ULL);
    return 1;
}
static int64_t __attribute__((ms_abi)) host_pal_qpc(int64_t out_ptr) {
    uint64_t ns = 0;
    (void)rbt_pal_clock_monotonic_ns(&ns);
    if (out_ptr) wr64((uint8_t *)(uintptr_t)out_ptr, ns / 100ULL);
    return 1;
}
static int64_t __attribute__((ms_abi)) host_pal_valloc(int64_t hint, int64_t size, int64_t type, int64_t prot) {
    (void)hint; (void)type; (void)prot;
    size_t pages = (size_t)(((uint64_t)size + PAGE_SIZE - 1) / PAGE_SIZE);
    if (pages == 0) pages = 1;
    void *p = rbt_pal_alloc_pages(0, pages, RBT_PROT_READWRITE);
    return (int64_t)(uintptr_t)p;
}
static int64_t __attribute__((ms_abi)) host_pal_vfree(int64_t addr, int64_t size, int64_t type) {
    (void)addr; (void)size; (void)type;
    return 1;
}
static int64_t __attribute__((ms_abi)) host_pal_heap_alloc(int64_t h, int64_t fl, int64_t sz) {
    (void)h; (void)fl;
    return host_pal_valloc(0, sz, 0x3000, 4);
}
static int64_t __attribute__((ms_abi)) host_pal_local_alloc(int64_t fl, int64_t sz) {
    (void)fl;
    return host_pal_valloc(0, sz, 0x3000, 4);
}
static int64_t __attribute__((ms_abi)) host_pal_sleep(int64_t ms) {
    if (ms > 0) (void)rbt_surface_wait((int32_t)(ms > 20 ? 20 : ms));
    return 0;
}

static uint64_t resolve_host_pal(const char *sym) {
    if (str_eq(sym, "GetCurrentThreadId")) return (uint64_t)(uintptr_t)&host_pal_get_tid;
    if (str_eq(sym, "GetTickCount")) return (uint64_t)(uintptr_t)&host_pal_get_tick;
    if (str_eq(sym, "QueryPerformanceFrequency")) return (uint64_t)(uintptr_t)&host_pal_qpf;
    if (str_eq(sym, "QueryPerformanceCounter")) return (uint64_t)(uintptr_t)&host_pal_qpc;
    if (str_eq(sym, "VirtualAlloc")) return (uint64_t)(uintptr_t)&host_pal_valloc;
    if (str_eq(sym, "VirtualFree")) return (uint64_t)(uintptr_t)&host_pal_vfree;
    if (str_eq(sym, "HeapAlloc") || str_eq(sym, "CoTaskMemAlloc")) return (uint64_t)(uintptr_t)&host_pal_heap_alloc;
    if (str_eq(sym, "LocalAlloc")) return (uint64_t)(uintptr_t)&host_pal_local_alloc;
    if (str_eq(sym, "Sleep")) return (uint64_t)(uintptr_t)&host_pal_sleep;
    return (uint64_t)(uintptr_t)&host_pal_stub0;
}

static uint64_t resolve_export(pe_module_t *mod, const char *sym_name, uint16_t ordinal, int by_ordinal, int depth) {
    if (!mod || !mod->base || mod->exp_rva == 0 || depth > 8) return 0;
    const uint8_t *b = mod->base;
    const uint8_t *ed = b + mod->exp_rva;
    uint32_t ord_base = rd32(ed + 16);
    uint32_t num_funcs = rd32(ed + 20);
    uint32_t num_names = rd32(ed + 24);
    uint32_t rva_funcs = rd32(ed + 28);
    uint32_t rva_names = rd32(ed + 32);
    uint32_t rva_ords  = rd32(ed + 36);
    uint32_t func_idx = 0xFFFFFFFFU;

    if (by_ordinal) {
        if (ordinal >= ord_base && (uint32_t)(ordinal - ord_base) < num_funcs)
            func_idx = (uint32_t)(ordinal - ord_base);
    } else if (sym_name) {
        for (uint32_t i = 0; i < num_names; i++) {
            uint32_t nrva = rd32(b + rva_names + i * 4);
            const char *en = (const char *)(b + nrva);
            if (str_eq(en, sym_name)) {
                func_idx = rd16(b + rva_ords + i * 2);
                break;
            }
        }
    }
    if (func_idx >= num_funcs) return 0;
    uint32_t target_rva = rd32(b + rva_funcs + func_idx * 4);
    if (target_rva == 0) return 0;

    /* Forwarder string inside export directory range */
    if (target_rva >= mod->exp_rva && target_rva < mod->exp_rva + mod->exp_size) {
        const char *fwd = (const char *)(b + target_rva);
        char dll_buf[64];
        size_t di = 0;
        while (fwd[di] && fwd[di] != '.' && di < sizeof(dll_buf) - 1) {
            dll_buf[di] = fwd[di];
            di++;
        }
        dll_buf[di] = 0;
        if (fwd[di] != '.') return 0;
        const char *fn = fwd + di + 1;
        pe_module_t *tmod = find_module(dll_buf);
        if (!tmod) return 0;
        if (fn[0] == '#') {
            uint16_t ford = 0;
            for (size_t k = 1; fn[k] >= '0' && fn[k] <= '9'; k++) ford = (uint16_t)(ford * 10 + (fn[k] - '0'));
            return resolve_export(tmod, NULL, ford, 1, depth + 1);
        }
        return resolve_export(tmod, fn, 0, 0, depth + 1);
    }
    return (uint64_t)(uintptr_t)(b + target_rva);
}

static pe_module_t *load_pe_from_asset(const char *mod_name, int resolve_imports) {
    pe_module_t *existing = find_module(mod_name);
    if (existing) return existing;
    int idx = find_asset(mod_name);
    if (idx < 0 || g_mod_count >= MAX_MODULES) return NULL;

    uint64_t raw_sz = 0;
    uint8_t *raw = load_asset_by_index(idx, &raw_sz);
    if (!raw || raw_sz < 0x100 || rd16(raw) != 0x5A4D) return NULL;

    uint32_t lfanew = rd32(raw + 0x3C);
    if (lfanew + 0x108 > raw_sz || rd32(raw + lfanew) != 0x00004550U) return NULL;
    uint16_t num_sec = rd16(raw + lfanew + 6);
    uint16_t opt_sz  = rd16(raw + lfanew + 20);
    const uint8_t *opt = raw + lfanew + 24;
    if (rd16(opt) != 0x020B) return NULL; /* PE32+ only */

    uint32_t entry_rva = rd32(opt + 16);
    uint64_t pref_base = rd64(opt + 24);
    uint32_t img_size  = rd32(opt + 56);
    uint32_t hdr_size  = rd32(opt + 60);
    uint32_t exp_rva   = rd32(opt + 112);
    uint32_t exp_size  = rd32(opt + 116);
    uint32_t imp_rva   = rd32(opt + 120);
    uint32_t rel_rva   = rd32(opt + 152);
    uint32_t rel_size  = rd32(opt + 156);

    size_t img_pages = (size_t)((img_size + PAGE_SIZE - 1) / PAGE_SIZE);
    uint8_t *img = (uint8_t *)rbt_pal_alloc_pages(0, img_pages, RBT_PROT_READWRITE);
    if (!img) return NULL;

    /* Copy headers */
    if (hdr_size <= raw_sz && hdr_size <= img_size) mem_copy(img, raw, hdr_size);

    /* Copy sections into initial RW image for relocation & IAT patching */
    const uint8_t *secs = opt + opt_sz;
    for (uint16_t s = 0; s < num_sec; s++) {
        const uint8_t *sh = secs + s * 40;
        uint32_t vsize = rd32(sh + 8);
        uint32_t vaddr = rd32(sh + 12);
        uint32_t rsize = rd32(sh + 16);
        uint32_t rptr  = rd32(sh + 20);
        if (rsize > 0 && rptr + rsize <= raw_sz && vaddr + rsize <= img_size) {
            mem_copy(img + vaddr, raw + rptr, rsize);
        }
        (void)vsize;
    }

    /* Apply x64 base relocations */
    int64_t delta = (int64_t)((uint64_t)(uintptr_t)img - pref_base);
    if (delta != 0 && rel_rva > 0 && rel_size > 0 && rel_rva + rel_size <= img_size) {
        uint32_t pos = 0;
        while (pos + 8 <= rel_size) {
            uint32_t blk_rva = rd32(img + rel_rva + pos);
            uint32_t blk_sz  = rd32(img + rel_rva + pos + 4);
            if (blk_sz < 8 || pos + blk_sz > rel_size) break;
            uint32_t entries = (blk_sz - 8) / 2;
            for (uint32_t e = 0; e < entries; e++) {
                uint16_t item = rd16(img + rel_rva + pos + 8 + e * 2);
                uint16_t type = item >> 12;
                uint16_t off  = item & 0x0FFF;
                uint32_t target = blk_rva + off;
                if (type == 10 && target + 8 <= img_size) {
                    uint64_t cur = rd64(img + target);
                    wr64(img + target, (uint64_t)((int64_t)cur + delta));
                } else if (type == 3 && target + 4 <= img_size) {
                    uint32_t cur = rd32(img + target);
                    wr32(img + target, (uint32_t)((int64_t)cur + delta));
                }
            }
            pos += blk_sz;
        }
    }

    /* Register module before resolving imports (supports cycles) */
    pe_module_t *m = &g_mods[g_mod_count++];
    size_t nm_len = 0;
    while (mod_name[nm_len] && nm_len < sizeof(m->name) - 1) { m->name[nm_len] = mod_name[nm_len]; nm_len++; }
    m->name[nm_len] = 0;
    m->base = img;
    m->image_size = img_size;
    m->entry_rva = entry_rva;
    m->exp_rva = exp_rva;
    m->exp_size = exp_size;

    /* Resolve IAT imports */
    if (resolve_imports && imp_rva > 0 && imp_rva < img_size) {
        const uint8_t *desc = img + imp_rva;
        while (rd32(desc + 12) != 0) {
            uint32_t ilt_rva  = rd32(desc + 0);
            uint32_t name_rva = rd32(desc + 12);
            uint32_t iat_rva  = rd32(desc + 16);
            if (ilt_rva == 0) ilt_rva = iat_rva;
            const char *dll_name = (const char *)(img + name_rva);
            pe_module_t *dep = NULL;
            int is_host_pal = str_eq_ci(dll_name, "rbt_host_pal.dll");
            if (!is_host_pal) {
                dep = find_module(dll_name);
                if (!dep) dep = load_pe_from_asset(dll_name, 1);
            }
            uint32_t off = 0;
            while (1) {
                uint64_t thunk = rd64(img + ilt_rva + off);
                if (thunk == 0) break;
                uint64_t addr = 0;
                if (is_host_pal) {
                    const char *sname = (const char *)(img + (uint32_t)(thunk & 0x7FFFFFFFULL) + 2);
                    addr = resolve_host_pal(sname);
                } else if (dep) {
                    if (thunk & (1ULL << 63)) {
                        addr = resolve_export(dep, NULL, (uint16_t)(thunk & 0xFFFF), 1, 0);
                    } else {
                        const char *sname = (const char *)(img + (uint32_t)(thunk & 0x7FFFFFFFULL) + 2);
                        addr = resolve_export(dep, sname, 0, 0, 0);
                    }
                }
                if (addr == 0) {
                    log_str("[NT-HOST] WARN unresolved import ");
                    log_str(dll_name);
                    log_str("!");
                    if (!(thunk & (1ULL << 63))) {
                        log_str((const char *)(img + (uint32_t)(thunk & 0x7FFFFFFFULL) + 2));
                    }
                    log_str("\n");
                    addr = (uint64_t)(uintptr_t)&host_pal_stub0;
                }
                wr64(img + iat_rva + off, addr);
                off += 8;
            }
            desc += 20;
        }
    }

    /* Enforce STRICT HARDWARE W^X on every executable section via DualCodeWx -> SealRx! */
    for (uint16_t s = 0; s < num_sec; s++) {
        const uint8_t *sh = secs + s * 40;
        uint32_t vsize = rd32(sh + 8);
        uint32_t vaddr = rd32(sh + 12);
        uint32_t rsize = rd32(sh + 16);
        uint32_t chars = rd32(sh + 36);
        uint32_t span = vsize > rsize ? vsize : rsize;
        if (span == 0) continue;
        size_t spages = (size_t)((span + PAGE_SIZE - 1) / PAGE_SIZE);
        uint64_t sec_va = (uint64_t)(uintptr_t)(img + vaddr);
        if (chars & 0x20000000U) { /* IMAGE_SCN_MEM_EXECUTE */
            /* Copy relocated code bytes to temporary staging buffer before carving DualCodeWx */
            uint8_t *stage = (uint8_t *)rbt_pal_alloc_pages(0, spages, RBT_PROT_READWRITE);
            if (!stage) return NULL;
            mem_copy(stage, img + vaddr, spages * PAGE_SIZE);
            uint64_t out_va = 0;
            int64_t rid = rbt_pal_alloc_dual_code(sec_va, spages, &out_va);
            if (rid < 0 || out_va != sec_va) {
                log_str("[NT-HOST] FAIL alloc_dual_code for "); log_str(mod_name); log_str("\n");
                (void)rbt_pal_free_pages(stage, spages);
                return NULL;
            }
            if (rbt_pal_write_dual_code(rid, 0, stage, spages * PAGE_SIZE) != 0 ||
                rbt_pal_seal_code_rx(rid) != 0) {
                log_str("[NT-HOST] FAIL seal_code_rx for "); log_str(mod_name); log_str("\n");
                (void)rbt_pal_free_pages(stage, spages);
                return NULL;
            }
            (void)rbt_pal_free_pages(stage, spages);
        }
    }

    (void)rbt_pal_free_pages(raw, (size_t)((raw_sz + PAGE_SIZE - 1) / PAGE_SIZE));
    return m;
}

/* ---- Prism/Sumi Surface + rbt_ring Input/Present Callbacks for Pure-F# rbt_nt.dll ---- */
static rbt_pal_surface_info_t g_surf;
static int64_t g_last_hwnd = 0;
static int g_win_ox = 0;
static int g_win_oy = 0;
static int g_win_w = 0;
static int g_win_h = 0;
static int g_cur_x = 0;
static int g_cur_y = 0;
static int g_presents = 0;
static int g_should_exit = 0;

typedef int64_t (__attribute__((ms_abi)) *fn0_t)(void);
typedef int64_t (__attribute__((ms_abi)) *fn1_t)(int64_t);
typedef int64_t (__attribute__((ms_abi)) *fn2_t)(int64_t, int64_t);
typedef int64_t (__attribute__((ms_abi)) *fn3_t)(int64_t, int64_t, int64_t);
typedef int64_t (__attribute__((ms_abi)) *fn5_t)(int64_t, int64_t, int64_t, int64_t, int64_t);
typedef void    (__attribute__((ms_abi)) *entry_t)(void);

static fn2_t g_inject_key = NULL;
static fn5_t g_inject_mouse = NULL;
static fn0_t g_composite_all = NULL;

static uint8_t *g_teb = NULL;
static uint8_t *g_peb = NULL;
static uint64_t *g_tls_a = NULL;
static uint64_t g_stack_base = 0;
static uint64_t g_stack_limit = 0;

static int64_t __attribute__((ms_abi)) cb_alloc_pages(int64_t hint, int64_t pages, int64_t prot) {
    (void)hint; (void)prot;
    if (pages <= 0 || pages > 65536) return 0;
    return (int64_t)(uintptr_t)rbt_pal_alloc_pages(0, (size_t)pages, RBT_PROT_READWRITE);
}

static int64_t __attribute__((ms_abi)) cb_free_pages(int64_t addr, int64_t pages) {
    if (!addr || pages <= 0) return 0;
    return rbt_pal_free_pages((void *)(uintptr_t)addr, (size_t)pages);
}

#define NT_POOL_SIZE 8

typedef struct {
    volatile uint32_t state; /* 0=unspawned, 1=idle, 2=running */
    volatile uint32_t wake_word;
    int64_t os_tid;
    int64_t win_tid;
    int64_t start_addr;
    int64_t param;
    uint8_t *teb;
    void *jb[5];
    rbt_pal_tls_t pal_tls;
} nt_thread_ctx_t;

static nt_thread_ctx_t g_tpool[NT_POOL_SIZE];
static volatile int64_t g_next_win_tid = 1002;
static fn1_t g_nt_exit_thread = NULL;

static nt_thread_ctx_t *find_current_pool_ctx(void) {
    int64_t otid = rbt_raw_syscall6(0x65, 0, 0, 0, 0, 0, 0);
    for (int i = 0; i < NT_POOL_SIZE; i++) {
        if (g_tpool[i].state != 0 && g_tpool[i].os_tid == otid) return &g_tpool[i];
    }
    return NULL;
}

void nt_child_thread_body(uint64_t arg0) {
    nt_thread_ctx_t *ctx = (nt_thread_ctx_t *)(uintptr_t)arg0;
    (void)rbt_pal_init_tls(&ctx->pal_tls);
    ctx->os_tid = rbt_raw_syscall6(0x65, 0, 0, 0, 0, 0, 0);
    for (;;) {
        if (ctx->state == 2) {
            if (ctx->teb) {
                wr64(ctx->teb + 0x48, (uint64_t)ctx->win_tid);
                (void)rbt_raw_syscall6(0x65, 2, (int64_t)(uintptr_t)ctx->teb, 0, 0, 0, 0);
            }
            if (__builtin_setjmp(ctx->jb) == 0) {
                int64_t rc = 0;
                if (ctx->start_addr) {
                    fn1_t fn = (fn1_t)(uintptr_t)ctx->start_addr;
                    rc = fn(ctx->param);
                }
                if (g_nt_exit_thread) {
                    (void)g_nt_exit_thread(rc);
                }
            }
            ctx->start_addr = 0;
            ctx->param = 0;
            ctx->state = 1; /* back to idle pool! */
            __sync_fetch_and_add(&ctx->wake_word, 1);
            (void)rbt_pal_futex_wake((uint32_t *)&ctx->wake_word, 1);
        }
        uint32_t w = ctx->wake_word;
        if (ctx->state == 1) {
            (void)rbt_pal_futex_wait((uint32_t *)&ctx->wake_word, w, 50000000ULL);
        }
    }
}

__attribute__((naked)) static void nt_child_thread_entry(uint64_t arg0) {
    (void)arg0;
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call nt_child_thread_body\n"
        "ud2\n");
}

static int64_t __attribute__((ms_abi)) cb_rbt_syscall(int64_t nr, int64_t op, int64_t a1, int64_t a2, int64_t a3, int64_t a4) {
    if (nr == 0x65 && op == 6) {
        /* NtPalUnified ThreadCtlGetTid (op=6) -> logical Win64 TID */
        nt_thread_ctx_t *c = find_current_pool_ctx();
        if (c && c->win_tid > 0) return c->win_tid;
        return 1001;
    }
    if (nr == 0x65 && op == 2) {
        if (a1 == 0) return 0;
        /* Preserve Win64 TEB NtTib.StackBase (+0x08), StackLimit (+0x10), Self (+0x30), ClientId (+0x40), TLS (+0x58), PEB (+0x60) */
        uint8_t *new_teb = (uint8_t *)(uintptr_t)a1;
        if (rd64(new_teb + 0x08) == 0 && g_stack_base)  wr64(new_teb + 0x08, g_stack_base);
        if (rd64(new_teb + 0x10) == 0 && g_stack_limit) wr64(new_teb + 0x10, g_stack_limit);
        if (rd64(new_teb + 0x30) == 0) wr64(new_teb + 0x30, (uint64_t)a1);
        if (rd64(new_teb + 0x40) == 0) wr64(new_teb + 0x40, 1000ULL);
        if (rd64(new_teb + 0x48) == 0) wr64(new_teb + 0x48, 1001ULL);
        if (rd64(new_teb + 0x58) == 0 && g_tls_a) wr64(new_teb + 0x58, (uint64_t)(uintptr_t)g_tls_a);
        if (rd64(new_teb + 0x60) == 0 && g_peb)   wr64(new_teb + 0x60, (uint64_t)(uintptr_t)g_peb);
        return rbt_raw_syscall6(0x65, 2, a1, 0, 0, 0, 0);
    }
    if (nr == 0x65 && op == 3) {
        /* Reusable Win64 worker pool over PalHost sysSpawnThread (0x1004) — supports unlimited short-lived threads! */
        int64_t wtid = __sync_fetch_and_add(&g_next_win_tid, 1);
        /* 1. Try to reuse an idle worker thread */
        for (int i = 0; i < NT_POOL_SIZE; i++) {
            if (g_tpool[i].state == 1) {
                g_tpool[i].win_tid = wtid;
                g_tpool[i].start_addr = a1;
                g_tpool[i].param = a2;
                g_tpool[i].state = 2;
                __sync_fetch_and_add(&g_tpool[i].wake_word, 1);
                (void)rbt_pal_futex_wake((uint32_t *)&g_tpool[i].wake_word, 1);
                return wtid;
            }
        }
        /* 2. Spawn a new pool worker up to NT_POOL_SIZE */
        for (int i = 0; i < NT_POOL_SIZE; i++) {
            if (g_tpool[i].state == 0) {
                size_t stack_pages = 64; /* 256 KiB stack */
                uint8_t *stk = (uint8_t *)rbt_pal_alloc_pages(0, stack_pages, RBT_PROT_READWRITE);
                uint8_t *cteb = (uint8_t *)rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
                if (!stk || !cteb) return -1;
                mem_zero(cteb, PAGE_SIZE);
                uint64_t stop = (uint64_t)(uintptr_t)(stk + stack_pages * PAGE_SIZE - 16);
                wr64(cteb + 0x08, stop);
                wr64(cteb + 0x10, (uint64_t)(uintptr_t)stk);
                wr64(cteb + 0x30, (uint64_t)(uintptr_t)cteb);
                wr64(cteb + 0x40, 1000ULL);
                wr64(cteb + 0x48, (uint64_t)wtid);
                if (g_tls_a) wr64(cteb + 0x58, (uint64_t)(uintptr_t)g_tls_a);
                if (g_peb)   wr64(cteb + 0x60, (uint64_t)(uintptr_t)g_peb);
                g_tpool[i].win_tid = wtid;
                g_tpool[i].start_addr = a1;
                g_tpool[i].param = a2;
                g_tpool[i].teb = cteb;
                g_tpool[i].state = 2;
                int64_t otid = rbt_pal_spawn_thread(nt_child_thread_entry, (void *)(uintptr_t)stop, (uint64_t)(uintptr_t)&g_tpool[i]);
                if (otid < 0) { g_tpool[i].state = 0; return -1; }
                g_tpool[i].os_tid = otid;
                log_str("[NT-INPROC] spawned pooled Win64 worker #"); log_dec(i);
                log_str(" os_tid="); log_dec(otid); log_str(" win_tid="); log_dec(wtid); log_str("\n");
                return wtid;
            }
        }
        return -1;
    }
    if (nr == 0x65 && op == 4) {
        nt_thread_ctx_t *c = find_current_pool_ctx();
        if (c) __builtin_longjmp(c->jb, 1);
        rbt_pal_exit_thread(a1);
    }
    if (nr == 0x64 && op == 0) {
        /* Route NtPalUnified FutexWait through PalHost cooperative scheduler (0x1006)! */
        uint64_t ns = (a3 <= 0) ? 100000000ULL : (uint64_t)a3;
        return (int64_t)rbt_pal_futex_wait((uint32_t *)(uintptr_t)a1, (uint32_t)a2, ns);
    }
    if (nr == 0x64 && (op == 1 || op == 2)) {
        uint32_t max_wake = (op == 2 || a2 <= 0) ? 0x7FFFFFFFU : (uint32_t)a2;
        return rbt_pal_futex_wake((uint32_t *)(uintptr_t)a1, max_wake);
    }
    if (nr == 0x63 && (op == 1 || op == 4)) {
        int64_t pages = (a2 + PAGE_SIZE - 1) / PAGE_SIZE;
        if (pages <= 0) pages = 1;
        return cb_alloc_pages(0, pages, 2);
    }
    if (nr == 0x63 && op == 2) {
        if (a1 && a2 > 0) return cb_free_pages(a1, (a2 + PAGE_SIZE - 1) / PAGE_SIZE);
        return 0;
    }
    return rbt_raw_syscall6(nr, op, a1, a2, a3, a4, 0);
}

static void __attribute__((ms_abi)) cb_on_exit(int64_t code) {
    log_str("[NT-HOST] Win64 app requested ExitProcess code=");
    log_dec(code);
    log_str("\n");
    rbt_surface_shutdown();
    rbt_pal_exit(code);
}

static int64_t __attribute__((ms_abi)) cb_on_present(int64_t hwnd, int64_t bits, int64_t w, int64_t h, int64_t stride, int64_t is_endpaint) {
    (void)is_endpaint;
    uint8_t *fb = (uint8_t *)rbt_surface_back_buffer();
    if (!fb || !bits || w <= 0 || h <= 0) return 1;
    g_last_hwnd = hwnd;
    g_win_w = (int)w;
    g_win_h = (int)h;

    int fw = (int)g_surf.width;
    int fh = (int)g_surf.height;
    int fstride = (int)g_surf.stride;

    /* Clean subtle neutral dialog backing fill */
    for (int y = 0; y < fh; y++) {
        uint32_t *row = (uint32_t *)(fb + y * fstride);
        for (int x = 0; x < fw; x++) row[x] = 0xFFF0F0F0U;
    }

    int ox = (fw > g_win_w) ? (fw - g_win_w) / 2 : 0;
    int oy = (fh > g_win_h) ? (fh - g_win_h) / 2 : 0;
    g_win_ox = ox;
    g_win_oy = oy;

    int cw = (g_win_w < fw - ox) ? g_win_w : (fw - ox);
    int ch = (g_win_h < fh - oy) ? g_win_h : (fh - oy);
    const uint8_t *src = (const uint8_t *)(uintptr_t)bits;

    for (int y = 0; y < ch; y++) {
        const uint32_t *srow = (const uint32_t *)(src + y * (int)stride);
        uint32_t *drow = (uint32_t *)(fb + (oy + y) * fstride + ox * 4);
        for (int x = 0; x < cw; x++) {
            drow[x] = srow[x] | 0xFF000000U;
        }
    }

    (void)rbt_surface_present(0, 0, fw, fh);
    g_presents++;
    if (g_presents == 1 || (g_presents % 10) == 0) {
        log_str("[NT-INPROC] present #"); log_dec(g_presents);
        log_str(" hwnd="); log_hex64((uint64_t)hwnd);
        log_str(" "); log_dec(w); log_str("x"); log_dec(h);
        log_str(" ntoskrnl=0 win32k=0 traps_0x70=0\n");
    }
    return 1;
}

/* Map Linux/RBT evdev keycodes (PS/2 i8042 / USB HID) to Win32 Virtual-Key codes */
static int evdev_to_vk(int code) {
    static const int map[128] = {
        [1]=0x1B, [2]='1', [3]='2', [4]='3', [5]='4', [6]='5', [7]='6', [8]='7', [9]='8', [10]='9', [11]='0',
        [12]=0xBD, [13]=0xBB, [14]=0x08, [15]=0x09,
        [16]='Q', [17]='W', [18]='E', [19]='R', [20]='T', [21]='Y', [22]='U', [23]='I', [24]='O', [25]='P',
        [26]=0xDB, [27]=0xDD, [28]=0x0D, [29]=0x11,
        [30]='A', [31]='S', [32]='D', [33]='F', [34]='G', [35]='H', [36]='J', [37]='K', [38]='L',
        [39]=0xBA, [40]=0xDE, [41]=0xC0, [42]=0x10, [43]=0xDC,
        [44]='Z', [45]='X', [46]='C', [47]='V', [48]='B', [49]='N', [50]='M',
        [51]=0xBC, [52]=0xBE, [53]=0xBF, [54]=0x10, [56]=0x12, [57]=0x20, [58]=0x14,
        [103]=0x26, [105]=0x25, [106]=0x27, [108]=0x28, [111]=0x2E
    };
    return (code >= 0 && code < 128) ? map[code] : 0;
}

static int g_idle_ticks = 0;

static int64_t __attribute__((ms_abi)) cb_idle_pump(void) {
    if (g_should_exit) return 0;
    g_idle_ticks++;
    if (g_idle_ticks == 1 || (g_idle_ticks % 40) == 0) {
        log_str("[NT-INPROC] idle_pump tick="); log_dec(g_idle_ticks);
        log_str(" presents="); log_dec(g_presents); log_str("\n");
    }
    if (g_presents == 0 && g_composite_all) {
        (void)g_composite_all();
    }
    (void)rbt_surface_wait(25);
    int32_t scalar = 0, mods = 0;
    int got_any = 0;
    while (rbt_surface_poll_input(&scalar, &mods) > 0) {
        if (scalar == -1 || ((scalar >> 24) & 0xFF) == 6) {
            g_should_exit = 1;
            return 0;
        }
        int tag = (scalar >> 24) & 0xFF;
        if (tag == 1 && g_inject_key) { /* key */
            int code = scalar & 0xFFFF;
            int val  = (scalar >> 16) & 0x3;
            int vk = evdev_to_vk(code);
            if (vk != 0) {
                /* Sync shift state from mods bit 0 */
                if ((mods & 1) && vk != 0x10) (void)g_inject_key(0x10, 1);
                (void)g_inject_key(vk, val != 0 ? 1 : 0);
                if ((mods & 1) && vk != 0x10) (void)g_inject_key(0x10, 0);
                got_any = 1;
            }
        } else if (tag == 2) { /* pointer move */
            g_cur_x = (scalar & 0xFFF) - g_win_ox;
            g_cur_y = ((scalar >> 12) & 0xFFF) - g_win_oy;
            if (g_inject_mouse && g_last_hwnd) {
                (void)g_inject_mouse(g_last_hwnd, 0x0200, g_cur_x, g_cur_y, 0);
            }
        } else if (tag == 3 && g_inject_mouse && g_last_hwnd) { /* mouse button */
            int code = scalar & 0xFFFF;
            int down = ((scalar >> 16) & 0x3) != 0;
            int msg = (code == 0x110) ? (down ? 0x0201 : 0x0202) : (down ? 0x0204 : 0x0205);
            log_str("[NT-INPROC] input click msg="); log_hex64((uint64_t)msg);
            log_str(" x="); log_dec(g_cur_x); log_str(" y="); log_dec(g_cur_y); log_str("\n");
            (void)g_inject_mouse(g_last_hwnd, msg, g_cur_x, g_cur_y, down ? 1 : 0);
            got_any = 1;
        }
    }
    (void)got_any;
    return 1;
}

static void write_wstr(uint16_t *dst, const char *src, size_t max_cch) {
    size_t i = 0;
    while (src[i] && i + 1 < max_cch) { dst[i] = (uint16_t)(unsigned char)src[i]; i++; }
    dst[i] = 0;
}

static rbt_pal_tls_t g_main_tls;

void nt_host_main(void) {
    (void)rbt_pal_init_tls(&g_main_tls);
    log_str("[NT-INPROC] mode=DirectInProcess ntoskrnl=0 win32k=0 traps_0x70=0 host=rbt_nt_host.elf\n");

    /* Verify Ring-0 Raw x64 NT `syscall` broker (NtQuerySystemTime SSN 0x005A) */
    uint64_t sys_time = 0;
    int64_t st_nt = nt_raw_syscall(0x005A, (int64_t)(uintptr_t)&sys_time, 0, 0, 0);
    log_str("[NT-INPROC] raw_nt_syscall NtQuerySystemTime status="); log_dec(st_nt);
    log_str(" ft="); log_hex64(sys_time); log_str("\n");

    /* Attach Prism/Sumi Surface/1 + 35-page rbt_ring */
    if (rbt_surface_init_ring(RBT_PAL_SURFACE_CAP_DEFAULT, RBT_PAL_PIPE_CAP_DEFAULT, (void *)RBT_RING_BASE_VA, &g_surf) != 0) {
        log_str("[NT-INPROC] FAIL rbt_surface_init_ring\n");
        rbt_pal_exit(1);
    }
    log_str("[NT-INPROC] surface_ring ready "); log_dec(g_surf.width); log_str("x"); log_dec(g_surf.height); log_str("\n");

    /* Load RPK1 asset catalog */
    int n_assets = load_rpk_catalog();
    log_str("[NT-INPROC] RPK1 assets="); log_dec(n_assets); log_str("\n");
    if (n_assets <= 0) rbt_pal_exit(2);

    /* Read target exe name from app.manifest */
    char target_exe[64] = "PUTTY.EXE";
    int mani_idx = find_asset("app.manifest");
    if (mani_idx >= 0) {
        uint64_t msz = 0;
        uint8_t *mb = load_asset_by_index(mani_idx, &msz);
        if (mb && msz > 0) {
            size_t k = 0;
            while (k < msz && k < sizeof(target_exe) - 1 && mb[k] != '\n' && mb[k] != '\r') {
                target_exe[k] = (char)mb[k];
                k++;
            }
            target_exe[k] = 0;
            (void)rbt_pal_free_pages(mb, (size_t)((msz + PAGE_SIZE - 1) / PAGE_SIZE));
        }
    }

    /* 1. Load canonical 100% pure-F# rbt_nt.dll FIRST */
    pe_module_t *rbt_nt = load_pe_from_asset("rbt_nt.dll", 1);
    if (!rbt_nt) {
        log_str("[NT-INPROC] FAIL load rbt_nt.dll\n");
        rbt_pal_exit(3);
    }
    log_str("[NT-INPROC] loaded pure-F# rbt_nt.dll at "); log_hex64((uint64_t)(uintptr_t)rbt_nt->base); log_str("\n");

    /* 2. Preload all code-free RO PE facades in the RPK1 bundle */
    for (int i = 0; i < g_asset_count; i++) {
        const char *nm = g_assets[i].name;
        if (str_eq_ci(nm, "rbt_nt.dll") || str_eq_ci(nm, "app.manifest") || str_eq_ci(nm, target_exe)) continue;
        (void)load_pe_from_asset(nm, 1);
    }

    /* 3. Load real unmodified target x64 Windows EXE */
    pe_module_t *exe = load_pe_from_asset(target_exe, 1);
    if (!exe) {
        log_str("[NT-INPROC] FAIL load target exe "); log_str(target_exe); log_str("\n");
        rbt_pal_exit(4);
    }
    log_str("[NT-INPROC] loaded unmodified Win64 "); log_str(target_exe);
    log_str(" at "); log_hex64((uint64_t)(uintptr_t)exe->base);
    log_str(" entry="); log_hex64((uint64_t)(uintptr_t)(exe->base + exe->entry_rva)); log_str("\n");

    /* 4. Bind pure-F# rbt_nt.dll onto RBT-OS native capabilities */
    fn2_t f_env_pages = (fn2_t)(uintptr_t)resolve_export(rbt_nt, "rbt_env_pages", 0, 0, 0);
    fn2_t f_bind_rbt  = (fn2_t)(uintptr_t)resolve_export(rbt_nt, "rbt_nt_wave3_bind_rbt_backend", 0, 0, 0);
    fn0_t f_w3_init   = (fn0_t)(uintptr_t)resolve_export(rbt_nt, "rbt_nt_wave3_init", 0, 0, 0);
    fn0_t f_gdi_rst   = (fn0_t)(uintptr_t)resolve_export(rbt_nt, "rbt_gdi_reset", 0, 0, 0);
    fn1_t f_set_pres  = (fn1_t)(uintptr_t)resolve_export(rbt_nt, "rbt_user_set_present", 0, 0, 0);
    fn1_t f_set_idle  = (fn1_t)(uintptr_t)resolve_export(rbt_nt, "rbt_user_set_idle_pump", 0, 0, 0);
    fn1_t f_reg_mod_u = (fn1_t)(uintptr_t)resolve_export(rbt_nt, "rbt_user_register_module", 0, 0, 0);
    fn3_t f_reg_pe    = (fn3_t)(uintptr_t)resolve_export(rbt_nt, "rbt_nt_wave3_register_pe_module", 0, 0, 0);
    fn1_t f_set_exit  = (fn1_t)(uintptr_t)resolve_export(rbt_nt, "rbt_nt_fill_set_exit_hook", 0, 0, 0);
    fn0_t f_proc_heap = (fn0_t)(uintptr_t)resolve_export(rbt_nt, "rbt_nt_GetProcessHeap", 0, 0, 0);

    g_inject_key     = (fn2_t)(uintptr_t)resolve_export(rbt_nt, "rbt_user_inject_key", 0, 0, 0);
    g_inject_mouse   = (fn5_t)(uintptr_t)resolve_export(rbt_nt, "rbt_user_inject_mouse", 0, 0, 0);
    g_composite_all  = (fn0_t)(uintptr_t)resolve_export(rbt_nt, "rbt_user_composite_all", 0, 0, 0);
    g_nt_exit_thread = (fn1_t)(uintptr_t)resolve_export(rbt_nt, "rbt_nt_ExitThread", 0, 0, 0);

    if (f_env_pages) (void)f_env_pages((int64_t)(uintptr_t)&cb_alloc_pages, (int64_t)(uintptr_t)&cb_free_pages);
    if (f_bind_rbt)  (void)f_bind_rbt((int64_t)(uintptr_t)&cb_rbt_syscall, 0);
    if (f_w3_init)   (void)f_w3_init();
    if (f_gdi_rst)   (void)f_gdi_rst();
    /* Warm up GDI static state (matching Wave 3d bring-up) */
    fn5_t f_create_bm = (fn5_t)(uintptr_t)resolve_export(rbt_nt, "rbt_nt_CreateBitmap", 0, 0, 0);
    fn1_t f_del_obj   = (fn1_t)(uintptr_t)resolve_export(rbt_nt, "rbt_nt_DeleteObject", 0, 0, 0);
    if (f_create_bm && f_del_obj) {
        int64_t tmp_bm = f_create_bm(1, 1, 1, 32, 0);
        if (tmp_bm) (void)f_del_obj(tmp_bm);
    }
    if (f_set_pres)  (void)f_set_pres((int64_t)(uintptr_t)&cb_on_present);
    if (f_set_idle)  (void)f_set_idle((int64_t)(uintptr_t)&cb_idle_pump);
    if (f_set_exit)  (void)f_set_exit((int64_t)(uintptr_t)&cb_on_exit);
    if (f_reg_mod_u) (void)f_reg_mod_u((int64_t)(uintptr_t)exe->base);

    /* Register main executable FIRST (index 0 -> GetModuleHandleW(NULL) == exe->base!), then all DLLs */
    uint16_t *wpool = (uint16_t *)rbt_pal_alloc_pages(0, 16, RBT_PROT_READWRITE);
    size_t woff = 0;
    if (f_reg_pe && wpool) {
        uint16_t *wn = wpool + woff; woff += 128;
        uint16_t *wp = wpool + woff; woff += 128;
        write_wstr(wn, exe->name, 120);
        char full[128] = "C:\\Program Files\\App\\";
        size_t fl = 0, k = 0;
        while (full[fl]) fl++;
        while (exe->name[k] && fl < 120) full[fl++] = exe->name[k++];
        full[fl] = 0;
        write_wstr(wp, full, 120);
        (void)f_reg_pe((int64_t)(uintptr_t)exe->base, (int64_t)(uintptr_t)wn, (int64_t)(uintptr_t)wp);
    }
    for (int i = 0; i < g_mod_count && f_reg_pe && wpool; i++) {
        if (&g_mods[i] == exe) continue;
        uint16_t *wn = wpool + woff; woff += 128;
        uint16_t *wp = wpool + woff; woff += 128;
        write_wstr(wn, g_mods[i].name, 120);
        char full[128] = "C:\\Windows\\System32\\";
        size_t fl = 20, k = 0;
        while (g_mods[i].name[k] && fl < 120) full[fl++] = g_mods[i].name[k++];
        full[fl] = 0;
        write_wstr(wp, full, 120);
        (void)f_reg_pe((int64_t)(uintptr_t)g_mods[i].base, (int64_t)(uintptr_t)wn, (int64_t)(uintptr_t)wp);
    }

    /* 5. Provision hardware x64 Win64 TEB/PEB/TLS via RBT-OS syscall 0x65 op=2 SetGsBase */
    uint8_t *teb    = (uint8_t *)rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    uint8_t *peb    = (uint8_t *)rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    uint8_t *params = (uint8_t *)rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    uint64_t *tls_a = (uint64_t *)rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    uint8_t *tls_b  = (uint8_t *)rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    mem_zero(teb, PAGE_SIZE);
    mem_zero(peb, PAGE_SIZE);
    mem_zero(params, PAGE_SIZE);
    mem_zero(tls_a, PAGE_SIZE);
    mem_zero(tls_b, PAGE_SIZE);
    tls_a[0] = (uint64_t)(uintptr_t)tls_b;
    int64_t proc_heap = f_proc_heap ? f_proc_heap() : 0x480000;
    uint64_t cur_rsp = 0;
    __asm__ volatile("movq %%rsp, %0" : "=r"(cur_rsp));
    g_stack_base  = (cur_rsp + 0x10000ULL) & ~0xFFFULL;
    g_stack_limit = (g_stack_base > 0x100000ULL) ? (g_stack_base - 0x100000ULL) : 0x10000ULL;
    wr64(teb + 0x08, g_stack_base);
    wr64(teb + 0x10, g_stack_limit);
    wr64(teb + 0x30, (uint64_t)(uintptr_t)teb);
    wr64(teb + 0x40, 1000ULL);
    wr64(teb + 0x48, 1001ULL);
    wr64(teb + 0x58, (uint64_t)(uintptr_t)tls_a);
    wr64(teb + 0x60, (uint64_t)(uintptr_t)peb);
    wr64(peb + 0x10, (uint64_t)(uintptr_t)exe->base);
    wr64(peb + 0x20, (uint64_t)(uintptr_t)params);
    wr64(peb + 0x30, (uint64_t)proc_heap);
    wr32(params + 0, 4096);
    wr32(params + 4, 1024);
    wr32(params + 8, 1);

    g_teb = teb;
    g_peb = peb;
    g_tls_a = tls_a;
    int64_t gs_rc = rbt_raw_syscall6(0x65, 2, (int64_t)(uintptr_t)teb, 0, 0, 0, 0);
    int64_t gs_get = rbt_raw_syscall6(0x65, 7, 0, 0, 0, 0, 0);
    uint64_t gs30 = 0, gs58 = 0;
    __asm__ volatile("movq %%gs:0x30, %0" : "=r"(gs30));
    __asm__ volatile("movq %%gs:0x58, %0" : "=r"(gs58));
    log_str("[NT-INPROC] SetGsBase(TEB="); log_hex64((uint64_t)(uintptr_t)teb);
    log_str(") rc="); log_dec(gs_rc);
    log_str(" get="); log_hex64((uint64_t)gs_get);
    log_str(" gs30="); log_hex64(gs30);
    log_str(" gs58="); log_hex64(gs58);
    log_str(" tls_a="); log_hex64((uint64_t)(uintptr_t)tls_a);
    log_str(" tls_b="); log_hex64((uint64_t)(uintptr_t)tls_b);
    log_str("\n");

    /* Initialize target EXE static TLS template if IMAGE_DIRECTORY_ENTRY_TLS is present */
    {
        uint32_t lfanew = rd32(exe->base + 0x3C);
        const uint8_t *opt = exe->base + lfanew + 24;
        uint32_t tls_rva = rd32(opt + 112 + 9 * 8);
        uint32_t tls_sz  = rd32(opt + 112 + 9 * 8 + 4);
        if (tls_rva > 0 && tls_sz >= 32 && tls_rva + 40 <= exe->image_size) {
            const uint8_t *td = exe->base + tls_rva;
            uint64_t raw_start = rd64(td + 0);
            uint64_t raw_end   = rd64(td + 8);
            uint64_t idx_addr  = rd64(td + 16);
            log_str("[NT-INPROC] TLS dir rva="); log_hex64(tls_rva);
            log_str(" raw="); log_hex64(raw_start); log_str(".."); log_hex64(raw_end);
            log_str(" idx_addr="); log_hex64(idx_addr); log_str("\n");
            if (idx_addr) wr32((uint8_t *)(uintptr_t)idx_addr, 0);
            if (raw_start && raw_end > raw_start) {
                size_t copy_sz = (size_t)(raw_end - raw_start);
                if (copy_sz <= PAGE_SIZE) mem_copy(tls_b, (const void *)(uintptr_t)raw_start, copy_sz);
            }
        }
    }

    /* Call DllMain(DLL_PROCESS_ATTACH) for any loaded pure user-space compat DLLs */
    for (int i = 0; i < g_mod_count; i++) {
        pe_module_t *dm = &g_mods[i];
        if (dm == rbt_nt || dm == exe || dm->entry_rva == 0) continue;
        fn3_t dll_main = (fn3_t)(uintptr_t)(dm->base + dm->entry_rva);
        log_str(" DllMain("); log_str(dm->name); log_str(")");
        (void)dll_main((int64_t)(uintptr_t)dm->base, 1, 0);
    }

    log_str(" invoking WinMainCRTStartup...\n");

    /* 6. Invoke unmodified x64 Windows GUI app entry point! */
    entry_t entry = (entry_t)(uintptr_t)(exe->base + exe->entry_rva);
    entry();

    log_str("[NT-INPROC] target exited cleanly presents="); log_dec(g_presents); log_str("\n");
    rbt_surface_shutdown();
    rbt_pal_exit(0);
}

__attribute__((naked, noreturn)) void _start(void) {
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call nt_host_main\n"
        "ud2\n");
}
