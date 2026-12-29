// Replaces rbt_submit_desktop.c in the native pipeline test: accepts the same frames,
// and writes each to standard output after its length. replay.fsx then executes them.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>

// Linux write(1, data, size), called directly from Win64 code.
static BOOL put(const void *data, uint64_t size)
{
    const char *at = data;
    while (size) {
        int64_t written;
        __asm__ volatile("syscall" : "=a"(written) : "a"(1LL), "D"(1LL), "S"(at), "d"(size)
                         : "rcx", "r11", "memory", "cc");
        if (written <= 0) return FALSE;
        at += written;
        size -= (uint64_t)written;
    }
    return TRUE;
}

BOOL WINAPI RbtSubmitGpu(HWND window, const uint32_t *frame, UINT bytes)
{
    if (!window || !frame || bytes < 28 || bytes > 4194304 || (bytes & 3)) return FALSE;
    return put(&bytes, sizeof bytes) && put(frame, bytes);
}
