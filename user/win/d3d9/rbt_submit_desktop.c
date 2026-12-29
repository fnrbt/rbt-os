// Desktop RbtSubmitGpu for d3d9.c and d3d11: hands one encoded GPU frame to the
// kernel with a direct NT system call, and waits for it and all earlier ones. For the
// D3D9 engine only, RbtSubmitDrawGpu need not wait, and RbtReadGpu also returns what the
// frame read back. Freestanding Win64, with no imports.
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

// NT convention: number in RAX, first argument in R10 because SYSCALL overwrites
// RCX and R11. The other argument registers are volatile too, so none is assumed
// to survive. RbtSubmitGpu's call ignores R9.
static inline BOOL gpuCall(uint32_t number, HWND window, const uint32_t *frame,
                           uint64_t lengths, void *output) {
    register HWND r10 __asm__("r10") = window;
    register const uint32_t *rdx __asm__("rdx") = frame;
    register uint64_t r8 __asm__("r8") = lengths;
    register void *r9 __asm__("r9") = output;
    int32_t status;
    __asm__ volatile("syscall"
                     : "=a"(status), "+r"(r10), "+r"(rdx), "+r"(r8), "+r"(r9)
                     : "a"(number)
                     : "rcx", "r11", "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5",
                       "memory", "cc");
    return status == 0;
}

BOOL WINAPI RbtSubmitGpu(HWND window, const uint32_t *frame, UINT bytes) {
    if (!window || !frame || bytes < SubmitMinBytes || bytes > SubmitMaxBytes || (bytes & 3))
        return FALSE;
    return gpuCall(SubmitGpuCall, window, frame, bytes, NULL);
}

#ifdef D3D9_ENGINE
enum {
    ReadGpuCall = 0x71000006,
    ReadMaxBytes = 1024,
    ReadMaxOutput = 262144,
    EnvelopeMagic = 0x31444e52,
    EnvelopeHeader = 16
};

// Marks a submission of RbtSubmitGpu's call as draws, in the upper half of its lengths.
#define DRAW_SUBMISSION ((uint64_t)1 << 32)

// Submit draws, which may still be running, or waiting to, on return. A later failure is
// reported by the next RbtSubmitGpu or RbtReadGpu, both of which wait for them. The frame has
// been copied by then. It cannot present a texture.
BOOL WINAPI RbtSubmitDrawGpu(HWND window, const uint32_t *frame, UINT bytes) {
    if (!window || !frame || bytes < SubmitMinBytes || bytes > SubmitMaxBytes || (bytes & 3) || frame[3])
        return FALSE;
    return gpuCall(SubmitGpuCall, window, frame, DRAW_SUBMISSION | bytes, NULL);
}

// Run one batch that ends in a readback and wait for its bytes. The envelope is
// magic, command bytes, grant count, presented texture, then the padded commands.
BOOL WINAPI RbtReadGpu(HWND window, const uint32_t *frame, UINT bytes, void *output, UINT outputBytes) {
    if (!window || !frame || bytes < SubmitMinBytes || bytes > ReadMaxBytes || (bytes & 3) ||
        !output || outputBytes < 4 || outputBytes > ReadMaxOutput || (outputBytes & 3))
        return FALSE;
    const UINT room = bytes - EnvelopeHeader;
    if (frame[0] != EnvelopeMagic || frame[1] > room || room - frame[1] > 3 || frame[2] || frame[3])
        return FALSE;
    return gpuCall(ReadGpuCall, window, frame, (uint64_t)outputBytes << 32 | bytes, output);
}
#endif
