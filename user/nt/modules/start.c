#include <stdint.h>
#include <stddef.h>

#define API __declspec(dllimport)
API void *RtlAllocateHeap(void *, unsigned, size_t);
API unsigned char RtlFreeHeap(void *, unsigned, void *);
API size_t RtlSizeHeap(void *, unsigned, void *);
API unsigned RtlGetProcessHeaps(unsigned, void **);
API unsigned RtlGetLastWin32Error(void);
API int NtQueryDefaultLocale(unsigned char, unsigned *);
API int NtQuerySystemInformation(unsigned, void *, unsigned, unsigned *);
extern int Probe(unsigned);
extern int CompatProbe(void);
extern int CsrProbe(void);
extern int CsrParameterProbe(void);
extern int CsrParameterProduce(void);
extern void Sample(unsigned, uint64_t, unsigned);

typedef struct { uint16_t length, capacity; uint16_t *text; } String;
static uint16_t directory[260] = {'C', ':', '\\', 0};
static uint16_t path[] = L"C:\\ReactOS\\System32";
static uint16_t exe[] = L"C:\\probe.exe";
static uint16_t environment[2];
// ReactOS allocates the TLS vector and copies the template. This native
// EXE has no loader-managed DLL entrypoints and needs no TLS callbacks.
static const uint32_t initial[] = {0x52425431, 0};
static volatile uint32_t indexSlot = UINT32_MAX;
static uint32_t *tls(void)
{
    uint32_t **vector;
    __asm__ volatile("movq %%gs:0x58, %0" : "=r"(vector));
    return vector && indexSlot == 0 ? vector[0] : NULL;
}
const struct {
    const uint32_t *start, *end;
    volatile uint32_t *index;
    const void *callbacks;
    uint32_t zero, flags;
} _tls_used = {initial, initial + 2, &indexSlot, NULL, 0, 0};
static __declspec(align(16)) unsigned char context[0x4d0];
#ifndef APP_DESKTOP
static inline uint64_t ticks(void)
{
    __asm__ volatile("lfence" ::: "memory");
    return __builtin_ia32_rdtsc();
}

static int exercise(unsigned identity, unsigned char *peb)
{
    void *heap = *(void **)(peb + 0x30), *all[8];
    unsigned char *ldr = *(unsigned char **)(peb + 0x18);
    if (!heap || !ldr || !ldr[4] || RtlGetProcessHeaps(8, all) < 2 || all[0] != heap) return 77;
    unsigned char *image = *(unsigned char **)(ldr + 0x10);
    unsigned char *library = *(unsigned char **)image;
    if (*(void **)(image + 0x30) != *(void **)(peb + 0x10) ||
        *(uintptr_t *)(library + 0x30) != 0x8001000000ULL) return 78;
    uint64_t begin = ticks();
    for (unsigned i = 0; i < 1024; ++i) {
        unsigned char *p = RtlAllocateHeap(heap, 8, 128);
        if (!p || p[127] || RtlSizeHeap(heap, 0, p) < 128) return 79;
        p[127] = 1;
        if (!RtlFreeHeap(heap, 0, p)) return 80;
    }
    if (identity == 1) Sample(1, ticks() - begin, 1024);
    int result = Probe(identity);
    if (!result) result = CompatProbe();
    if (result) return result;
    unsigned locale = 0;
    if (NtQueryDefaultLocale(0, &locale) || locale != 0x409) return 81;
    if (NtQueryDefaultLocale(0, (unsigned *)0x8001000000ULL) >= 0 ||
        NtQuerySystemInformation(0, (void *)0x8000030ff0ULL, 64, NULL) >= 0) return 82;
    if (identity == 1) {
        begin = ticks();
        for (int i = 0; i < 8192; ++i)
            if (RtlGetLastWin32Error() != 0x12340000 + identity) return 83;
        Sample(2, ticks() - begin, 8192);
        begin = ticks();
        for (int i = 0; i < 256; ++i)
            if (NtQueryDefaultLocale(0, &locale) || locale != 0x409) return 84;
        Sample(3, ticks() - begin, 256);
    }
    return 0;
}

#endif

// The only address bound before process initialization is LdrInitializeThunk.
// All ordinary imports are resolved by ReactOS, not the offline packer.
int Start(unsigned identity)
{
    unsigned char *teb;
    __asm__("movq %%gs:0x30, %0" : "=r"(teb));
    unsigned char *peb = *(unsigned char **)(teb + 0x60);
    unsigned char *params = *(unsigned char **)(peb + 0x20);
    *(void **)(teb + 0x1478) = *(void **)(teb + 0x10);
    *(String *)(teb + 0x1258) = (String){0, 522, (uint16_t *)(teb + 0x1268)};
    *(unsigned *)(teb + 0x108) = 0x409;
    *(uintptr_t *)(teb + 0x7d8) = *(uintptr_t *)(teb + 0x40);
    *(uintptr_t *)(teb + 0x7e0) = *(uintptr_t *)(teb + 0x48);
    *(uintptr_t *)(peb + 0xa0) = 0x8000e10000ULL;
    *(uintptr_t *)(peb + 0xa8) = 0x8000e30000ULL;
    *(uintptr_t *)(peb + 0xb0) = 0x8000e50000ULL;
    *(unsigned *)(peb + 0xb8) = 1;
    *(int64_t *)(peb + 0xc0) = -300000000LL;
    *(size_t *)(peb + 0xc8) = 65536;
    *(size_t *)(peb + 0xd0) = 8192;
    *(size_t *)(peb + 0xd8) = 65536;
    *(size_t *)(peb + 0xe0) = 4096;
    *(unsigned *)(peb + 0xec) = (4096 - 0x358) / sizeof(void *);
    *(void **)(peb + 0xf0) = peb + 0x358;
    *(unsigned *)(peb + 0x118) = 5;
    *(unsigned *)(peb + 0x11c) = 2;
    *(unsigned *)(peb + 0x120) = 3790;
    *(unsigned *)(peb + 0x124) = 2;
    *(String *)(params + 0x38) = (String){6, sizeof directory, directory};
    *(String *)(params + 0x50) = (String){sizeof path - 2, sizeof path, path};
    *(String *)(params + 0x60) = (String){sizeof exe - 2, sizeof exe, exe};
    *(void **)(params + 0x80) = environment;
    typedef void (*Loader)(void *, void *, void *, void *);
    Loader init = *(Loader *)0x8000e01000ULL;
#ifndef APP_DESKTOP
    uint64_t begin = ticks();
#endif
    init(NULL, (void *)0x8001000000ULL, NULL, context);
    uint32_t *data = tls();
    if (!data || data == initial || data[0] != initial[0] || data[1] != 0) return 85;
    data[0] = identity;
#ifndef APP_DESKTOP
    if (identity == 3) return CsrParameterProduce();
    if (identity == 1) Sample(0, ticks() - begin, 1);
    int result = exercise(identity, peb);
    if (result) return result;
    result = CsrParameterProbe();
    if (result) return result;
    result = CsrProbe();
    if (result) return 100 + result;
    if (data[0] != identity || initial[0] != 0x52425431) return 86;
#endif
    typedef int (*Attach)(void *, unsigned, void *);
    const uintptr_t *startup = (const uintptr_t *)0x8000e01000ULL;
    if (startup[1]) {
        *(uintptr_t *)(peb + 0x98) = 0x8000e02000ULL;
        if (!((Attach)startup[2])((void *)startup[1], 1, NULL)) return 90;
        if (!((Attach)startup[4])((void *)startup[3], 1, NULL)) return 91;
        typedef unsigned (*Directory)(uint16_t *, unsigned);
        for (unsigned i = 0; i < 2; ++i) {
            uint16_t buffer[64];
            unsigned length = ((Directory)startup[5+i])(buffer, 64);
            if (length != (i ? 19 : 10) || buffer[length]) return 92;
            for (unsigned j = 0; j < length; ++j) if (buffer[j] != path[j]) return 93;
        }
#ifdef APP_DESKTOP
        // Only after NTDLL and BaseSrv/Kernel32 are ready, transfer the
        // process identity to the separately mapped graphical executable.
        void *heaps[8];
        if (RtlGetProcessHeaps(8, heaps) < 2 || heaps[0] != *(void **)(peb + 0x30)) return 96;
        *(uintptr_t *)(peb + 0x10) = startup[7];
        ((void (*)(void *, unsigned))startup[9])((void *)startup[10], (unsigned)startup[11]);
        int status = ((int (*)(void))startup[8])();
#endif
        if (!((Attach)startup[4])((void *)startup[3], 0, NULL)) return 94;
        if (!((Attach)startup[2])((void *)startup[1], 0, NULL)) return 95;
#ifdef APP_DESKTOP
        return status;
#endif
    }
    return 0;
}
