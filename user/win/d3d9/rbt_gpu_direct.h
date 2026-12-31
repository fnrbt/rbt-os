// Freestanding MS-x64 <-> SysV-x64 direct bridge into shared-.text Rbt.Gpu.rbo
// (DirectGpuContext). Shared by Win32 d3d9.dll and d3d11.dll with zero CRT imports.
//
// Architectural principle:
//   Rbt.Gpu.rbo is pure code (immutable RX .text, private .data) and confers zero
//   ambient authority. Authority comes strictly from the process's kernel/IOMMU-
//   enforced GPU command-ring, DMA staging pool, and display-surface capabilities
//   described by RbtDirectGpuDesc.
//
// Fast path (direct ring active):
//   - 0 IPC, 0 RND1 serialization copies, 0 txEnvelope 256 KB copies
//   - 0 syscalls per draw / VB-IB Lock-Unlock / Texture LockRect-UnlockRect
//   - 1 doorbell per Present() (MMIO write or single lightweight syscall 0x71000000)
#ifndef RBT_GPU_DIRECT_H
#define RBT_GPU_DIRECT_H

#include <stdint.h>
#include <stddef.h>

// Magic constants matching rbt-gpu/src/DirectGpuContext.fs
#define RBT_DIRECT_GPU_MAGIC      0x31474252u  // "RBG1"
#define RBT_DIRECT_GPU_VERSION    1u
#define RBT_DIRECT_GPU_CAP_VA     UINT64_C(0x8002700000)

// Capability flags in RbtDirectGpuDesc.flags
#define RBT_GPU_CAP_RING_ACTIVE      (1u << 0)
#define RBT_GPU_CAP_DMA_ACTIVE       (1u << 1)
#define RBT_GPU_CAP_MMIO_DOORBELL    (1u << 2)
#define RBT_GPU_CAP_PRESENT_SURFACE  (1u << 3)

// Direct 64-byte SPSC ring command opcodes (matching DirectGpuContext.fs)
#define RBT_GPU_CMD_BATCH_PTR        1u
#define RBT_GPU_CMD_DRAW             2u
#define RBT_GPU_CMD_DMA_UPLOAD_TEX   3u
#define RBT_GPU_CMD_DMA_UPLOAD_BUF   4u
#define RBT_GPU_CMD_CREATE_TEX       5u
#define RBT_GPU_CMD_DESTROY_OBJ      6u
#define RBT_GPU_CMD_PRESENT          7u
#define RBT_GPU_CMD_READBACK         8u
#define RBT_GPU_CMD_COPY_TARGET      9u
#define RBT_GPU_CMD_CREATE_SAMPLER   10u
#define RBT_GPU_CMD_CREATE_SRGB_VIEW 11u

// Ring descriptor flags
#define RBT_GPU_FLAG_PRESENT         (1u << 0)
#define RBT_GPU_FLAG_INDEXED         (1u << 1)
#define RBT_GPU_FLAG_WAIT_FENCE      (1u << 2)
#define RBT_GPU_FLAG_ZERO_COPY_DMA   (1u << 3)

// Lightweight doorbell syscall (used ONLY on Present() when doorbell_va == 0)
#define RBT_GPU_DOORBELL_SYSCALL     0x71000000u

// O(1) DirectGpuContext pipeline cache dimensions (256 slots x 32 bytes = 8 KiB)
#define RBT_GPU_PIPELINE_CACHE_SLOTS 256u
#define RBT_GPU_PIPELINE_CACHE_BYTES (RBT_GPU_PIPELINE_CACHE_SLOTS * 32u)

// SysV-x64 function pointer types resolved from shared-.text Rbt.Gpu.rbo ([<NoAllocSysV>]).
// Clang targeting x86_64-w64-windows-gnu supports __attribute__((sysv_abi)), and we also
// provide explicit freestanding inline-asm MS-x64 <-> SysV-x64 trampolines below.
typedef uint64_t RbtGpuSysVAddr;

// Resolved [<NoAlloc; NoAllocSysV>] entrypoint table inside immutable RX Rbt.Gpu.rbo .text
struct RbtGpuRboVtbl {
    RbtGpuSysVAddr direct_init;            // rbt_gpu_direct_init(ctx, ringBase, ringCap, dmaBase, dmaGpuVa, dmaSize)
    RbtGpuSysVAddr ring_emit_cmd;          // rbt_gpu_ring_emit_cmd(ctx, opFlags, arg0, arg1, arg2, arg3)
    RbtGpuSysVAddr ring_submit_batch;      // rbt_gpu_ring_submit_batch(ctx, cmdPtr, cmdBytes, flags)
    RbtGpuSysVAddr ring_submit_draw;       // rbt_gpu_ring_submit_draw(ctx, pipe, vbVa, ibVa, params, flags)
    RbtGpuSysVAddr ring_emit_dma_upload;   // rbt_gpu_ring_emit_dma_upload(ctx, dst, srcVa, offXY, extSz, pitchFmt)
    RbtGpuSysVAddr ring_present;           // rbt_gpu_ring_present(ctx, surface, w, h, flags)
    RbtGpuSysVAddr ring_wait_fence;        // rbt_gpu_ring_wait_fence(ctx, fence)
    RbtGpuSysVAddr dma_alloc;              // rbt_gpu_dma_alloc(ctx, bytes, align)
    RbtGpuSysVAddr dma_gpu_va;             // rbt_gpu_dma_gpu_va(ctx, cpuVa)
    RbtGpuSysVAddr cache_lookup_pipeline;  // rbt_gpu_cache_lookup_pipeline(cacheBase, keyA, keyB, keyC)
    RbtGpuSysVAddr cache_insert_pipeline;  // rbt_gpu_cache_insert_pipeline(cacheBase, keyA, keyB, keyC, handle)
    RbtGpuSysVAddr bc_decode;              // rbt_gpu_bc_decode(mode, color, alpha, pixel)
    RbtGpuSysVAddr reserved[4];
};
_Static_assert(sizeof(struct RbtGpuRboVtbl) == 128, "RbtGpuRboVtbl size");

// Fixed 64-byte cache-line-aligned ring descriptor (matches DirectGpuContext.fs)
struct RbtDirectRingCmd {
    uint32_t opcode;
    uint32_t flags;
    uint64_t arg0;
    uint64_t arg1;
    uint64_t arg2;
    uint64_t arg3;
    uint64_t arg4;
    uint64_t fence;
    uint64_t seq;
};
_Static_assert(sizeof(struct RbtDirectRingCmd) == 64, "RbtDirectRingCmd size");

// Process-private GPU capability control block (offsets verified against DirectGpuContext.fs)
struct RbtDirectGpuDesc {
    uint32_t magic;                // 0:   0x31474252 ("RBG1")
    uint32_t version;              // 4:   1
    uint32_t flags;                // 8:   RBT_GPU_CAP_*
    uint32_t vmid;                 // 12:  kernel/IOMMU VMID
    uint64_t context_id;           // 16:  kernel context ID
    uint64_t cap_token;            // 24:  kernel capability token
    uint64_t ring_base;            // 32:  CPU VA of SPSC command ring
    uint64_t ring_mask;            // 40:  ring_capacity - 1 (power-of-2 minus 1)
    uint64_t ring_write_head;      // 48:  producer byte offset
    uint64_t ring_read_tail;       // 56:  consumer byte offset
    uint64_t doorbell_va;          // 64:  MMIO doorbell VA (or 0 for syscall 0x71000000)
    uint64_t doorbell_count;       // 72:  doorbells rung (1 per Present)
    uint64_t last_fence;           // 80:  monotonic submitted fence
    uint64_t completed_fence;      // 88:  monotonic completed fence
    uint64_t dma_base;             // 96:  CPU VA of GPU-mapped DMA staging pool
    uint64_t dma_gpu_va;           // 104: IOMMU/GPU VA of dma_base
    uint64_t dma_size;             // 112: DMA staging pool bytes
    uint64_t dma_alloc_cursor;     // 120: bump cursor inside DMA pool
    uint64_t submitted_cmds;       // 128: telemetry: total ring cmds
    uint64_t submitted_draws;      // 136: telemetry: total draws/batches
    uint64_t submitted_dma_ops;    // 144: telemetry: zero-copy DMA uploads
    uint64_t submitted_dma_bytes;  // 152: telemetry: zero-copy DMA bytes
    uint64_t present_seq;          // 160: monotonic Present sequence
    uint64_t present_surface;      // 168: last presented surface handle
    uint64_t readback_base;        // 176: optional DMA readback VA
    uint64_t readback_size;        // 184: optional DMA readback bytes
    uint64_t pipeline_cache_va;    // 192: private 256-slot O(1) pipeline cache VA
    uint64_t cache_hits;           // 200: telemetry: O(1) pipeline cache hits
    uint64_t cache_misses;         // 208: telemetry: O(1) pipeline cache misses
    uint64_t reserved;             // 216: reserved
    struct RbtGpuRboVtbl vtbl;     // 224: shared-.text Rbt.Gpu.rbo entrypoints
};
_Static_assert(offsetof(struct RbtDirectGpuDesc, ring_base) == 32 &&
               offsetof(struct RbtDirectGpuDesc, ring_write_head) == 48 &&
               offsetof(struct RbtDirectGpuDesc, doorbell_va) == 64 &&
               offsetof(struct RbtDirectGpuDesc, last_fence) == 80 &&
               offsetof(struct RbtDirectGpuDesc, dma_base) == 96 &&
               offsetof(struct RbtDirectGpuDesc, dma_alloc_cursor) == 120 &&
               offsetof(struct RbtDirectGpuDesc, submitted_cmds) == 128 &&
               offsetof(struct RbtDirectGpuDesc, submitted_dma_ops) == 144 &&
               offsetof(struct RbtDirectGpuDesc, present_seq) == 160 &&
               offsetof(struct RbtDirectGpuDesc, pipeline_cache_va) == 192 &&
               offsetof(struct RbtDirectGpuDesc, vtbl) == 224,
               "RbtDirectGpuDesc ABI must match DirectGpuContext.fs");

// ============================================================================
// Freestanding MS-x64 <-> SysV-x64 & Rbt.Gpu.rbo Trampolines (0 imports, 0 heap)
//
// 1. Pure scalar [<NoAlloc; NoAllocSysV>] entrypoints (rbt_gpu_bc_decode,
//    rbt_gpu_pipeline_hash, etc.) use standard System V AMD64 ABI via
//    __attribute__((sysv_abi)).
// 2. Direct ring/DMA/cache [<NoAlloc>] entrypoints exported from Rbt.Gpu.rbo
//    via `rbtc --dynamic-rbo --export ...` use rbtc's compact stack-argument
//    calling convention (arg0 at [rbp+16], return in rax, zero heap, zero
//    .text relocations). The inline-asm trampolines below preserve all MS-x64
//    callee-saved registers and 16-byte stack alignment with zero CRT imports.
// ============================================================================
#if defined(__x86_64__) && (defined(__clang__) || defined(__GNUC__))
typedef int64_t (__attribute__((sysv_abi)) *rbt_sysv2_fn)(int64_t, int64_t);
typedef int64_t (__attribute__((sysv_abi)) *rbt_sysv3_fn)(int64_t, int64_t, int64_t);
typedef int64_t (__attribute__((sysv_abi)) *rbt_sysv4_fn)(int64_t, int64_t, int64_t, int64_t);

static inline int64_t rbtGpuCallSysV2(RbtGpuSysVAddr fn, int64_t a0, int64_t a1) {
    return ((rbt_sysv2_fn)(uintptr_t)fn)(a0, a1);
}
static inline int64_t rbtGpuCallSysV3(RbtGpuSysVAddr fn, int64_t a0, int64_t a1, int64_t a2) {
    return ((rbt_sysv3_fn)(uintptr_t)fn)(a0, a1, a2);
}
static inline int64_t rbtGpuCallSysV4(RbtGpuSysVAddr fn, int64_t a0, int64_t a1, int64_t a2, int64_t a3) {
    return ((rbt_sysv4_fn)(uintptr_t)fn)(a0, a1, a2, a3);
}

static inline int64_t rbtGpuCallRbo2(RbtGpuSysVAddr fn, int64_t a0, int64_t a1) {
    const int64_t args[2] = { a0, a1 };
    int64_t ret;
    __asm__ volatile(
        "push %%r13\n\t"
        "push %%r15\n\t"
        "push 8(%[p])\n\t"
        "push 0(%[p])\n\t"
        "call *%[fn]\n\t"
        "add $16, %%rsp\n\t"
        "pop %%r15\n\t"
        "pop %%r13\n\t"
        : "=a"(ret)
        : [fn] "r"(fn), [p] "r"(args), "m"(args)
        : "rcx", "rdx", "rsi", "rdi", "r8", "r9", "r10", "r11",
          "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "memory", "cc");
    return ret;
}

static inline int64_t rbtGpuCallRbo3(RbtGpuSysVAddr fn, int64_t a0, int64_t a1, int64_t a2) {
    const int64_t args[3] = { a0, a1, a2 };
    int64_t ret;
    __asm__ volatile(
        "push %%r13\n\t"
        "push %%r15\n\t"
        "sub $8, %%rsp\n\t"
        "push 16(%[p])\n\t"
        "push 8(%[p])\n\t"
        "push 0(%[p])\n\t"
        "call *%[fn]\n\t"
        "add $32, %%rsp\n\t"
        "pop %%r15\n\t"
        "pop %%r13\n\t"
        : "=a"(ret)
        : [fn] "r"(fn), [p] "r"(args), "m"(args)
        : "rcx", "rdx", "rsi", "rdi", "r8", "r9", "r10", "r11",
          "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "memory", "cc");
    return ret;
}

static inline int64_t rbtGpuCallRbo4(RbtGpuSysVAddr fn, int64_t a0, int64_t a1, int64_t a2, int64_t a3) {
    const int64_t args[4] = { a0, a1, a2, a3 };
    int64_t ret;
    __asm__ volatile(
        "push %%r13\n\t"
        "push %%r15\n\t"
        "push 24(%[p])\n\t"
        "push 16(%[p])\n\t"
        "push 8(%[p])\n\t"
        "push 0(%[p])\n\t"
        "call *%[fn]\n\t"
        "add $32, %%rsp\n\t"
        "pop %%r15\n\t"
        "pop %%r13\n\t"
        : "=a"(ret)
        : [fn] "r"(fn), [p] "r"(args), "m"(args)
        : "rcx", "rdx", "rsi", "rdi", "r8", "r9", "r10", "r11",
          "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "memory", "cc");
    return ret;
}

static inline int64_t rbtGpuCallRbo5(RbtGpuSysVAddr fn, int64_t a0, int64_t a1, int64_t a2, int64_t a3, int64_t a4) {
    const int64_t args[5] = { a0, a1, a2, a3, a4 };
    int64_t ret;
    __asm__ volatile(
        "push %%r13\n\t"
        "push %%r15\n\t"
        "sub $8, %%rsp\n\t"
        "push 32(%[p])\n\t"
        "push 24(%[p])\n\t"
        "push 16(%[p])\n\t"
        "push 8(%[p])\n\t"
        "push 0(%[p])\n\t"
        "call *%[fn]\n\t"
        "add $48, %%rsp\n\t"
        "pop %%r15\n\t"
        "pop %%r13\n\t"
        : "=a"(ret)
        : [fn] "r"(fn), [p] "r"(args), "m"(args)
        : "rcx", "rdx", "rsi", "rdi", "r8", "r9", "r10", "r11",
          "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "memory", "cc");
    return ret;
}

static inline int64_t rbtGpuCallRbo6(RbtGpuSysVAddr fn, int64_t a0, int64_t a1, int64_t a2,
                                     int64_t a3, int64_t a4, int64_t a5) {
    const int64_t args[6] = { a0, a1, a2, a3, a4, a5 };
    int64_t ret;
    __asm__ volatile(
        "push %%r13\n\t"
        "push %%r15\n\t"
        "push 40(%[p])\n\t"
        "push 32(%[p])\n\t"
        "push 24(%[p])\n\t"
        "push 16(%[p])\n\t"
        "push 8(%[p])\n\t"
        "push 0(%[p])\n\t"
        "call *%[fn]\n\t"
        "add $48, %%rsp\n\t"
        "pop %%r15\n\t"
        "pop %%r13\n\t"
        : "=a"(ret)
        : [fn] "r"(fn), [p] "r"(args), "m"(args)
        : "rcx", "rdx", "rsi", "rdi", "r8", "r9", "r10", "r11",
          "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "memory", "cc");
    return ret;
}

// Single lightweight doorbell syscall (0x71000000) used ONLY on Present() when
// no hardware MMIO doorbell page (doorbell_va == 0) is mapped.
static inline void rbtGpuRingDoorbellSyscall(uint64_t contextId, uint64_t writeHead, uint64_t fence) {
    register uint64_t r10 __asm__("r10") = contextId;
    register uint64_t rdx __asm__("rdx") = writeHead;
    register uint64_t r8 __asm__("r8") = fence;
    uint32_t nr = RBT_GPU_DOORBELL_SYSCALL;
    int32_t status;
    __asm__ volatile("syscall"
                     : "=a"(status), "+r"(r10), "+r"(rdx), "+r"(r8)
                     : "a"(nr)
                     : "rcx", "r11", "memory", "cc");
    (void)status;
}
#endif

// Per-DLL direct GPU capability pointer (bound by RBT-OS loader / DirectGpuAnchor,
// NULL when running without a direct GPU ring capability, e.g. legacy software replay).
// Anchor structure in .data lets the RBT-OS PE loader locate & bind g_rbtDirectGpu
// without adding any non-standard PE exports to d3d9.def / d3d11.def.
struct RbtDirectGpuAnchor {
    uint64_t magic;                  // 0x3130555047544252ULL ("RBTGPU01")
    struct RbtDirectGpuDesc **slot;  // &g_rbtDirectGpu
};
#define RBT_DIRECT_GPU_ANCHOR_MAGIC UINT64_C(0x3130555047544252)

// Inline helpers operating on a bound RbtDirectGpuDesc *
static inline struct RbtDirectGpuDesc *rbtGpuDirectValid(struct RbtDirectGpuDesc *desc) {
    if (!desc || desc->magic != RBT_DIRECT_GPU_MAGIC || desc->version != RBT_DIRECT_GPU_VERSION)
        return NULL;
    if (!(desc->flags & RBT_GPU_CAP_RING_ACTIVE) || !desc->vtbl.ring_submit_batch)
        return NULL;
    return desc;
}

static inline int rbtGpuDirectSubmitBatch(struct RbtDirectGpuDesc *desc, const void *cmdPtr,
                                          uint32_t cmdBytes, uint32_t presentSurface) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !cmdPtr || cmdBytes == 0) return 0;
    const int64_t flags = presentSurface ? RBT_GPU_FLAG_PRESENT : 0;
    const int64_t res = rbtGpuCallRbo4(desc->vtbl.ring_submit_batch,
                                       (int64_t)(uintptr_t)desc,
                                       (int64_t)(uintptr_t)cmdPtr,
                                       (int64_t)cmdBytes,
                                       flags);
    if (res <= 0) return 0;
    if (presentSurface && desc->doorbell_va == 0) {
        rbtGpuRingDoorbellSyscall(desc->context_id, desc->ring_write_head, (uint64_t)res);
    }
    return 1;
}

static inline int rbtGpuDirectPresent(struct RbtDirectGpuDesc *desc, uint64_t surfaceHandle,
                                      uint32_t width, uint32_t height, uint32_t flags) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !desc->vtbl.ring_present) return 0;
    const int64_t fence = rbtGpuCallRbo5(desc->vtbl.ring_present,
                                         (int64_t)(uintptr_t)desc,
                                         (int64_t)surfaceHandle,
                                         (int64_t)width,
                                         (int64_t)height,
                                         (int64_t)flags);
    if (fence <= 0) return 0;
    if (desc->doorbell_va == 0) {
        rbtGpuRingDoorbellSyscall(desc->context_id, desc->ring_write_head, (uint64_t)fence);
    }
    return 1;
}

static inline void *rbtGpuDirectDmaAlloc(struct RbtDirectGpuDesc *desc, uint64_t bytes, uint64_t align) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !(desc->flags & RBT_GPU_CAP_DMA_ACTIVE) || !desc->vtbl.dma_alloc) return NULL;
    const int64_t va = rbtGpuCallRbo3(desc->vtbl.dma_alloc,
                                      (int64_t)(uintptr_t)desc,
                                      (int64_t)bytes,
                                      (int64_t)align);
    return (void *)(uintptr_t)va;
}

static inline uint64_t rbtGpuDirectDmaGpuVa(struct RbtDirectGpuDesc *desc, const void *cpuPtr) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !(desc->flags & RBT_GPU_CAP_DMA_ACTIVE) || !desc->vtbl.dma_gpu_va || !cpuPtr) return 0;
    return (uint64_t)rbtGpuCallRbo2(desc->vtbl.dma_gpu_va,
                                    (int64_t)(uintptr_t)desc,
                                    (int64_t)(uintptr_t)cpuPtr);
}

static inline int rbtGpuDirectEmitDmaTex(struct RbtDirectGpuDesc *desc, uint64_t dstTexHandle,
                                         uint64_t srcGpuVa, uint32_t x, uint32_t y,
                                         uint32_t width, uint32_t height, uint32_t pitch, uint32_t d3dFormat) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !desc->vtbl.ring_emit_dma_upload || !srcGpuVa) return 0;
    const int64_t dstXY = ((int64_t)x) | (((int64_t)y) << 32);
    const int64_t extent = ((int64_t)width) | (((int64_t)height) << 32);
    // Bit 63 = 0 => 2D texture DMA upload; low32 = pitch, bits 32..62 = format tag
    const int64_t pitchFmt = ((int64_t)pitch) | (((int64_t)(d3dFormat & 0x7FFFFFFFu)) << 32);
    return rbtGpuCallRbo6(desc->vtbl.ring_emit_dma_upload,
                          (int64_t)(uintptr_t)desc,
                          (int64_t)dstTexHandle,
                          (int64_t)srcGpuVa,
                          dstXY,
                          extent,
                          pitchFmt) > 0;
}

static inline int rbtGpuDirectEmitDmaBuf(struct RbtDirectGpuDesc *desc, uint64_t dstBufHandle,
                                         uint64_t srcGpuVa, uint64_t dstOffset, uint64_t byteCount) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !desc->vtbl.ring_emit_dma_upload || !srcGpuVa || !byteCount) return 0;
    // Bit 63 = 1 => linear buffer DMA upload
    const int64_t pitchFmt = (int64_t)(UINT64_C(1) << 63);
    return rbtGpuCallRbo6(desc->vtbl.ring_emit_dma_upload,
                          (int64_t)(uintptr_t)desc,
                          (int64_t)dstBufHandle,
                          (int64_t)srcGpuVa,
                          (int64_t)dstOffset,
                          (int64_t)byteCount,
                          pitchFmt) > 0;
}

static inline int rbtGpuDirectEmitCmd(struct RbtDirectGpuDesc *desc, uint32_t opcode, uint32_t flags,
                                      uint64_t arg0, uint64_t arg1, uint64_t arg2, uint64_t arg3) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !desc->vtbl.ring_emit_cmd) return 0;
    const int64_t opFlags = ((int64_t)opcode) | (((int64_t)flags) << 32);
    return rbtGpuCallRbo6(desc->vtbl.ring_emit_cmd,
                          (int64_t)(uintptr_t)desc,
                          opFlags,
                          (int64_t)arg0,
                          (int64_t)arg1,
                          (int64_t)arg2,
                          (int64_t)arg3) > 0;
}

static inline uint64_t rbtGpuDirectCacheLookup(struct RbtDirectGpuDesc *desc,
                                               uint64_t keyA, uint64_t keyB, uint64_t keyC) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !desc->pipeline_cache_va || !desc->vtbl.cache_lookup_pipeline) return 0;
    const int64_t hit = rbtGpuCallRbo4(desc->vtbl.cache_lookup_pipeline,
                                       (int64_t)desc->pipeline_cache_va,
                                       (int64_t)keyA,
                                       (int64_t)keyB,
                                       (int64_t)keyC);
    if (hit) desc->cache_hits++;
    else desc->cache_misses++;
    return (uint64_t)hit;
}

static inline uint64_t rbtGpuDirectCacheInsert(struct RbtDirectGpuDesc *desc,
                                               uint64_t keyA, uint64_t keyB, uint64_t keyC, uint64_t handle) {
    desc = rbtGpuDirectValid(desc);
    if (!desc || !desc->pipeline_cache_va || !desc->vtbl.cache_insert_pipeline) return 0;
    return (uint64_t)rbtGpuCallRbo5(desc->vtbl.cache_insert_pipeline,
                                    (int64_t)desc->pipeline_cache_va,
                                    (int64_t)keyA,
                                    (int64_t)keyB,
                                    (int64_t)keyC,
                                    (int64_t)handle);
}

#endif // RBT_GPU_DIRECT_H
