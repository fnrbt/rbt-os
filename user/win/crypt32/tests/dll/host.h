// Shared by host.c, which is Linux code, and the Win64 code in kernel32.c and consumer.c.
#pragma once
#include <stdint.h>

#define WINAPI_ABI __attribute__((ms_abi))

enum Section { SectionCreate, SectionEnter, SectionLeave, SectionDelete };

typedef void WINAPI_ABI ThreadEntry(void *);

struct Host {
    const char *mode; // "trust" or "deny"
    int64_t (WINAPI_ABI *resource)(int64_t service, int64_t op, void *buffer, int64_t length);
    void (WINAPI_ABI *revoke)(void);
    // A file by "own/NAME" or "other/NAME", ending right before an unmapped page.
    const uint8_t *(WINAPI_ABI *file)(const char *name, uint32_t *size);
    uint8_t *(WINAPI_ABI *exact)(uint32_t size); // Likewise, for the caller to fill.
    void (WINAPI_ABI *unmap)(const void *, uint32_t size);
    // KERNEL32. Freed memory faults on any later use, and so does running past an allocation.
    void *(WINAPI_ABI *alloc)(uint64_t size);
    int32_t (WINAPI_ABI *free)(void *);
    int64_t (WINAPI_ABI *allocations)(void);
    void (WINAPI_ABI *section)(int32_t what, void **section);
    void (WINAPI_ABI *setError)(uint32_t);
    uint32_t (WINAPI_ABI *getError)(void);
    int64_t (WINAPI_ABI *thread)(ThreadEntry *, void *);
    void (WINAPI_ABI *join)(int64_t);
    void (WINAPI_ABI *fail)(int32_t line, const char *what);
    void (WINAPI_ABI *exit)(uint32_t code); // ExitProcess
};

typedef void WINAPI_ABI TestEntry(const struct Host *);
