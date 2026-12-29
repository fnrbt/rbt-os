// Desktop RbtSubmitGpu for d3d9.c and d3d11: hands one encoded GPU frame to the
// kernel with a direct NT system call. Freestanding Win64, with no imports.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>

#if !defined(__clang__) || !defined(_WIN64) || !defined(__x86_64__)
#error "rbt_submit_desktop.c needs clang targeting amd64 Windows"
#endif

enum {
    SubmitGpuCall = 0x71000002,
    SubmitMinBytes = 28,
    SubmitMaxBytes = 4194304
};

BOOL WINAPI RbtSubmitGpu(HWND window, const uint32_t *frame, UINT bytes) {
    if (!window || !frame || bytes < SubmitMinBytes || bytes > SubmitMaxBytes || (bytes & 3))
        return FALSE;

    // NT convention: number in RAX, first argument in R10 because SYSCALL
    // overwrites RCX and R11. The length is widened so R8 has no stale high bits.
    register HWND r10 __asm__("r10") = window;
    register const uint32_t *rdx __asm__("rdx") = frame;
    register uint64_t r8 __asm__("r8") = bytes;
    int32_t status;
    __asm__ volatile("syscall"
                     : "=a"(status)
                     : "a"(SubmitGpuCall), "r"(r10), "r"(rdx), "r"(r8)
                     : "rcx", "r11", "memory", "cc");
    return status == 0;
}
