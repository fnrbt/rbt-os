// Replaces rbt_submit_desktop.c in the native pipeline test: accepts the same frames,
// and writes each to standard output after its length. replay.fsx then executes them.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>

enum { Stdout = 1, Stderr = 2 };

// Linux write(descriptor, data, size), called directly from Win64 code.
static BOOL put(int64_t descriptor, const void *data, uint64_t size)
{
    const char *at = data;
    while (size) {
        int64_t written;
        __asm__ volatile("syscall" : "=a"(written) : "a"(1LL), "D"(descriptor), "S"(at), "d"(size)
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
    return put(Stdout, &bytes, sizeof bytes) && put(Stdout, frame, bytes);
}

// The capture keeps the order of submission, which is all that replay needs.
BOOL WINAPI RbtSubmitDrawGpu(HWND window, const uint32_t *frame, UINT bytes)
{
    if (!window || !frame || bytes < 28 || frame[3]) return FALSE; // Draws cannot present.
    return RbtSubmitGpu(window, frame, bytes);
}

// Capture is one way: nothing executes the frame until replay, so no bytes can come
// back. Always fails, leaving the output and the captured frames untouched.
BOOL WINAPI RbtReadGpu(HWND window, const uint32_t *frame, UINT bytes, void *output, UINT outputBytes)
{
    static const char message[] =
        "native-submit.c: RbtReadGpu: native capture cannot read back; "
        "tests/blit.sh tests the live round trip\n";
    (void)window; (void)frame; (void)bytes; (void)output; (void)outputBytes;
    put(Stderr, message, sizeof message - 1);
    return FALSE;
}
