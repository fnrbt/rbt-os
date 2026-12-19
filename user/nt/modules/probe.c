#include <stdint.h>
#include <stddef.h>

#define API __declspec(dllimport)
API void *RtlImageNtHeader(void *);
API void *RtlImageDirectoryEntryToData(void *, unsigned char, unsigned short, uint32_t *);
API uint32_t RtlComputeCrc32(uint32_t, const void *, uint32_t);
API void RtlSetLastWin32Error(uint32_t);
API uint32_t RtlGetLastWin32Error(void);
extern const char __ImageBase;

int Probe(unsigned identity)
{
    void *exe = (void *)&__ImageBase;
    void *dll = (void *)(uintptr_t)0x8001000000ULL;
    const uint32_t *nt = RtlImageNtHeader(dll);
    if (!nt || *nt != 0x4550 || !RtlImageNtHeader(exe)) return 71;
    uint32_t length = 0;
    const uint32_t *exports = RtlImageDirectoryEntryToData(dll, 1, 0, &length);
    if (!exports || length < 40 || exports[6] < 1) return 72;
    if (!RtlImageDirectoryEntryToData(exe, 1, 1, &length) || length < 20) return 73;
    if (RtlComputeCrc32(0, "123456789", 9) != 0xcbf43926) return 74;
    if (RtlGetLastWin32Error() != 0) return 75;
    RtlSetLastWin32Error(0x12340000 + identity);
    return RtlGetLastWin32Error() == 0x12340000 + identity ? 0 : 76;
}
