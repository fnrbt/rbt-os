// Desktop GPU submission bridge for d3d9.dll:
//
// Primary fast path (RBT-OS Direct Shared-.text Rbt.Gpu.rbo / DirectGpuContext):
//   Calls directly in-process via MS-x64 <-> SysV-x64 trampolines into the
//   process's mapped immutable-RX Rbt.Gpu.rbo .text, writing 64-byte descriptors
//   straight into the process's kernel/IOMMU-enforced GPU SPSC command ring.
//   Result: 0 IPC, 0 RND1 copies, 0 syscall 0x71000002, 0 syscall 0x71 (renderCall),
//   and 1 doorbell per Present().
//
// Fallback path (only when no direct GPU ring capability is bound):
//   Falls back cleanly to legacy NT syscall 0x71000002 / 0x71000006.
//
// Freestanding Win64, with zero CRT/DLL imports.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include "rbt_gpu_direct.h"

#if !defined(__clang__) || !defined(_WIN64) || !defined(__x86_64__)
#error "rbt_submit_desktop.c needs clang targeting amd64 Windows"
#endif

extern struct RbtDirectGpuDesc *g_rbtDirectGpu;

enum {
    SubmitGpuCall = 0x71000002,
    SubmitMinBytes = 28,
    SubmitMaxBytes = 4194304
};

static inline struct RbtDirectGpuDesc *activeDirectGpu(void) {
    struct RbtDirectGpuDesc *desc = rbtGpuDirectValid(g_rbtDirectGpu);
#ifdef RBT_DIRECT_GPU_AUTO_VA
    if (!desc) {
        struct RbtDirectGpuDesc *mapped = (struct RbtDirectGpuDesc *)(uintptr_t)RBT_DIRECT_GPU_CAP_VA;
        desc = rbtGpuDirectValid(mapped);
        if (desc) g_rbtDirectGpu = desc;
    }
#endif
    return desc;
}

// Legacy NT syscall fallback (ONLY used when no direct GPU ring is bound).
static inline BOOL gpuCall(uint32_t number, HWND window, const uint32_t *frame,
                           uint64_t lengths, void *output) {
    for (int attempt = 0; attempt < 4; ++attempt) {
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
        if (status == 0) return TRUE;
        if ((uint32_t)status != 0xC000022Du) return FALSE; // STATUS_RETRY
    }
    return FALSE;
}

BOOL WINAPI RbtSubmitGpu(HWND window, const uint32_t *frame, UINT bytes) {
    if (!window || !frame || bytes < SubmitMinBytes || bytes > SubmitMaxBytes || (bytes & 3))
        return FALSE;
    struct RbtDirectGpuDesc *desc = activeDirectGpu();
    if (desc) {
        // frame[3] is the presented texture handle (nonzero ONLY on Present()).
        // Non-present batches emit straight into the SPSC ring (0 syscalls, 0 doorbells).
        // Present() emits into the ring and rings 1 doorbell for the whole frame.
        return rbtGpuDirectSubmitBatch(desc, frame, bytes, frame[3]) != 0;
    }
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

// Marks a submission of legacy RbtSubmitGpu's call as draws, in the upper half of its lengths.
#define DRAW_SUBMISSION ((uint64_t)1 << 32)

// Submit draws directly into the process's SPSC GPU ring via in-process Rbt.Gpu.rbo.
// 0 syscalls, 0 RND1 IPC copies, 0 doorbells (doorbell rings once at Present()).
BOOL WINAPI RbtSubmitDrawGpu(HWND window, const uint32_t *frame, UINT bytes) {
    if (!window || !frame || bytes < SubmitMinBytes || bytes > SubmitMaxBytes || (bytes & 3) || frame[3])
        return FALSE;
    struct RbtDirectGpuDesc *desc = activeDirectGpu();
    if (desc) {
        return rbtGpuDirectSubmitBatch(desc, frame, bytes, 0) != 0;
    }
    return gpuCall(SubmitGpuCall, window, frame, DRAW_SUBMISSION | bytes, NULL);
}

// Run one batch that ends in a readback and wait for its bytes.
BOOL WINAPI RbtReadGpu(HWND window, const uint32_t *frame, UINT bytes, void *output, UINT outputBytes) {
    if (!window || !frame || bytes < SubmitMinBytes || bytes > ReadMaxBytes || (bytes & 3) ||
        !output || outputBytes < 4 || outputBytes > ReadMaxOutput || (outputBytes & 3))
        return FALSE;
    const UINT room = bytes - EnvelopeHeader;
    if (frame[0] != EnvelopeMagic || frame[1] > room || room - frame[1] > 3 || frame[2] || frame[3])
        return FALSE;
    struct RbtDirectGpuDesc *desc = activeDirectGpu();
    if (desc && desc->readback_base && desc->readback_size >= outputBytes) {
        if (!rbtGpuDirectEmitCmd(desc, RBT_GPU_CMD_READBACK, RBT_GPU_FLAG_WAIT_FENCE,
                                 (uint64_t)(uintptr_t)frame, (uint64_t)bytes,
                                 desc->readback_base, (uint64_t)outputBytes))
            return FALSE;
        const uint64_t fence = desc->last_fence + 1;
        desc->last_fence = fence;
        if (desc->doorbell_va) {
            *(volatile uint64_t *)(uintptr_t)desc->doorbell_va = desc->ring_write_head;
        } else {
            rbtGpuRingDoorbellSyscall(desc->context_id, desc->ring_write_head, fence);
        }
        desc->doorbell_count++;
        if (desc->vtbl.ring_wait_fence) {
            while (rbtGpuCallRbo2(desc->vtbl.ring_wait_fence, (int64_t)(uintptr_t)desc, (int64_t)fence) == 0) {
                __asm__ volatile("pause" ::: "memory");
            }
        }
        volatile const uint32_t *src = (volatile const uint32_t *)(uintptr_t)desc->readback_base;
        uint32_t *dst = (uint32_t *)output;
        for (UINT i = 0; i < outputBytes / 4; ++i) dst[i] = src[i];
        return TRUE;
    }
    return gpuCall(ReadGpuCall, window, frame, (uint64_t)outputBytes << 32 | bytes, output);
}
#endif
