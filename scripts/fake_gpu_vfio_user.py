#!/usr/bin/env python3
import argparse
import array
import errno
import mmap
import os
import socket
import struct
import time


HDR = struct.Struct("<HHIII")
HDR_SIZE = HDR.size

VFIO_USER_VERSION = 1
VFIO_USER_DMA_MAP = 2
VFIO_USER_DMA_UNMAP = 3
VFIO_USER_DEVICE_GET_INFO = 4
VFIO_USER_DEVICE_GET_REGION_INFO = 5
VFIO_USER_DEVICE_GET_REGION_IO_FDS = 6
VFIO_USER_DEVICE_GET_IRQ_INFO = 7
VFIO_USER_DEVICE_SET_IRQS = 8
VFIO_USER_REGION_READ = 9
VFIO_USER_REGION_WRITE = 10
VFIO_USER_DMA_READ = 11
VFIO_USER_DMA_WRITE = 12
VFIO_USER_DEVICE_RESET = 13
VFIO_USER_REGION_WRITE_MULTI = 15

VFIO_USER_F_REPLY = 0x1
VFIO_USER_F_NO_REPLY = 0x10
VFIO_USER_F_ERROR = 0x20

VFIO_DMA_MAP_FLAG_READ = 1 << 0
VFIO_DMA_MAP_FLAG_WRITE = 1 << 1

VFIO_DEVICE_FLAGS_RESET = 1 << 0
VFIO_DEVICE_FLAGS_PCI = 1 << 1

VFIO_REGION_INFO_FLAG_READ = 1 << 0
VFIO_REGION_INFO_FLAG_WRITE = 1 << 1

VFIO_PCI_BAR0_REGION_INDEX = 0
VFIO_PCI_BAR_REGION_COUNT = 6
VFIO_PCI_ROM_REGION_INDEX = 6
VFIO_PCI_CONFIG_REGION_INDEX = 7
VFIO_PCI_VGA_REGION_INDEX = 8
VFIO_PCI_NUM_REGIONS = 9
VFIO_PCI_NUM_IRQS = 5
VFIO_PCI_INTX_IRQ_INDEX = 0
VFIO_PCI_MSI_IRQ_INDEX = 1
VFIO_PCI_MSIX_IRQ_INDEX = 2
VFIO_PCI_ERR_IRQ_INDEX = 3
VFIO_PCI_REQ_IRQ_INDEX = 4

VFIO_IRQ_INFO_EVENTFD = 1 << 0
VFIO_IRQ_INFO_MASKABLE = 1 << 1
VFIO_IRQ_INFO_AUTOMASKED = 1 << 2
VFIO_IRQ_INFO_NORESIZE = 1 << 3

VFIO_IRQ_SET_DATA_EVENTFD = 1 << 2
VFIO_IRQ_SET_ACTION_TRIGGER = 1 << 5

PCI_STATUS_CAP_LIST = 1 << 4
PCI_CAP_ID_MSI = 0x05
PCI_CAP_ID_MSIX = 0x11
PCI_CAP_ID_EXP = 0x10
# PCIe DEVCAP2 atomic-op completer bits (bits 7..9 in DEVCAP2).
PCI_EXP_DEVCAP2_ATOMIC_COMP32 = 1 << 7
PCI_EXP_DEVCAP2_ATOMIC_COMP64 = 1 << 8
PCI_EXP_DEVCAP2_ATOMIC_COMP128 = 1 << 9
PCI_EXP_DEVCAP2_ATOMIC_ROUTE = 1 << 6
PCIE_CAP_OFFSET = 0x90
PCI_MSIX_CAP_OFFSET = 0xC0
# MSI-X table lives in BAR5 at a high offset (well above the SMU register
# window). 16 vectors × 16 bytes = 256 bytes plus a 2-byte PBA.
PCI_MSIX_TABLE_BAR = 5
PCI_MSIX_TABLE_OFFSET = 0x3F000
PCI_MSIX_PBA_OFFSET = 0x3F800
PCI_MSIX_NUM_VECTORS = 8
PCI_MSI_CAP_OFFSET = 0x80
PCI_MSI_FLAGS_64BIT = 1 << 7

MAGIC = 0x46534750
VERSION = 1
REG_MAGIC = 0x00
REG_VERSION = 0x04
REG_FB_BASE = 0x10
REG_FB_SIZE = 0x18
REG_WIDTH = 0x20
REG_HEIGHT = 0x24
REG_STRIDE = 0x28
REG_FORMAT = 0x2C
REG_CONTROL = 0x30
REG_FLUSH_X = 0x40
REG_FLUSH_Y = 0x44
REG_FLUSH_W = 0x48
REG_FLUSH_H = 0x4C
REG_FLUSH_CMD = 0x50
REG_MODE_W = 0x60
REG_MODE_H = 0x64
REG_MODE_BPP = 0x68
FB_OFFSET = 0x1000
I915_FORCEWAKE_REQ_ACK = {
    0xA188: 0x130044,
    0xA278: 0x0D84,
    0xA540: 0x0D50,
    0xA548: 0x0D58,
    0xA560: 0x0D70,
}
I915_RESET_CTL_REGS = {
    0x20D0,
    0x220D0,
    0x1C00D0,
    0x1D00D0,
    0x1C80D0,
}
I915_SELF_CLEAR_REGS = {
    # Global reset control is written with bit 0 and then polled until clear.
    0x941C,
}
I915_PROBE_DEFAULTS = {
    # Gen12 slice enable. i915 warns if this is not exactly one on ADL-S.
    0x9138: 0x00000001,
    # SKL_FUSE_STATUS: bit 31 = download done, bits 27..22 = PG_DIST_STATUS(0..5).
    # Report all power groups distributed so the wait loop never trips.
    0x42000: 0xFFC00000,
}
I915_GGC_CONFIG = 0x50
I915_GGC_GGMS_8M = 0x00C0
I915_GGTT_BASE = 0x800000
I915_GGTT_SIZE = 0x800000
I915_GGTT_PTE_SIZE = 8
I915_GGTT_PAGE_SIZE = 4096
I915_GGTT_PTE_VALID = 1 << 0
I915_GGTT_PTE_ADDR_MASK = 0x0000FFFFFFFFF000
I915_FB_WRITE_SIGNATURE = b"FSC-I915-FB0-PROBE-20260511\n"
I915_FB_WRITE_SECONDARY_SIGNATURE = b"FSC-I915-FB0-PAGE1-20260511\n"
I915_FB_WRITE_SECONDARY_OFFSET = I915_GGTT_PAGE_SIZE
I915_PLANE_CTL_ENABLE = 1 << 31
I915_PLANE_CTL_TILED_MASK = 0x00001C00
I915_PLANE_CTL_TILED_LINEAR = 0
I915_PLANE_CTL_FORMAT_MASK = 0x0F000000
I915_PLANE_CTL_FORMAT_XRGB_8888 = 0x04000000
I915_PLANE_STRIDE_MASK = 0x00000FFF
I915_PLANE_SURF_ADDR_MASK = 0xFFFFF000
I915_DSB_BASE = 0x70B00
I915_DSB_PIPE_STRIDE = 0x1000
I915_DSB_ID_STRIDE = 0x100
I915_DSB_ID_COUNT = 3
I915_DSB_HEAD_OFF = 0x0
I915_DSB_TAIL_OFF = 0x4
I915_DSB_CTRL_OFF = 0x8
I915_DSB_INTERRUPT_OFF = 0x28
I915_DSB_CURRENT_HEAD_OFF = 0x2C
I915_DSB_ENABLE = 1 << 31
I915_DSB_OPCODE_SHIFT = 24
I915_DSB_OPCODE_NOOP = 0x0
I915_DSB_OPCODE_MMIO_WRITE = 0x1
I915_DSB_OPCODE_INDEXED_WRITE = 0x9
I915_DSB_OPCODE_GOSUB = 0xC
I915_DSB_REG_VALUE_MASK = 0x000FFFFF
I915_DSB_GOSUB_HEAD_SHIFT = 26
I915_DSB_GOSUB_TAIL_MASK = (1 << I915_DSB_GOSUB_HEAD_SHIFT) - 1
I915_POWER_WELL_CTL_REGS = {
    0x45404,
    0x45504,
}
# DBUF_CTL_S(slice) for Gen11+ display buffer power: bit 31 = request, bit 30 = state.
# Linux polls bit 30 after setting bit 31; mirror it so the wait succeeds.
I915_DBUF_CTL_REGS = {
    0x45008,
    0x44FE8,
    0x44300,
    0x44304,
    0x44308,
    0x4430C,
}
I915_DBUF_CTL_REQUEST = 1 << 31
I915_DBUF_CTL_STATE = 1 << 30
# PCU mailbox (PCODE) — Linux writes parameters to DATA, then writes the command
# to MAILBOX with bit 31 set, and polls until bit 31 clears.  Bits 0-7 are the
# returned error code (0 = success).  Acknowledge immediately with success.
I915_PCU_MAILBOX = 0x138124
I915_PCU_DATA = 0x138128
I915_PCU_DATA1 = 0x13812C
I915_PCU_READY = 1 << 31
I915_PCU_ERROR_MASK = 0xFF
# CDCLK / DE PLL enable: bit 31 = PLL_ENABLE → mirror to bit 30 (PLL_LOCK);
# bit 23 = FREQ_REQ → mirror to bit 22 (FREQ_REQ_ACK).  LCPLL1_CTL uses the
# same ENABLE/LOCK layout.
I915_PLL_LOCK_REGS = {
    0x46070,  # BXT_DE_PLL_ENABLE
    0x46010,  # LCPLL1_CTL
}
I915_PLL_ENABLE_BIT = 1 << 31
I915_PLL_LOCK_BIT = 1 << 30
I915_PLL_FREQ_REQ_BIT = 1 << 23
I915_PLL_FREQ_REQ_ACK_BIT = 1 << 22
I915_DP_AUX_CTL_REGS = {
    0x64010: 0x64014,
    0x64110: 0x64114,
    0x64210: 0x64214,
    0x64310: 0x64314,
    0x64410: 0x64414,
}
DP_AUX_CH_CTL_SEND_BUSY = 1 << 31
DP_AUX_CH_CTL_DONE = 1 << 30
DP_AUX_CH_CTL_TIME_OUT_ERROR = 1 << 28
DP_AUX_CH_CTL_RECEIVE_ERROR = 1 << 25
DP_AUX_CH_CTL_MESSAGE_SIZE_MASK = 0x1F << 20
DP_AUX_CH_CTL_MESSAGE_SIZE_SHIFT = 20
DP_AUX_NATIVE_WRITE = 0x8
DP_AUX_NATIVE_READ = 0x9
DP_AUX_I2C_WRITE = 0x0
DP_AUX_I2C_READ = 0x1
DP_AUX_I2C_WRITE_STATUS_UPDATE = 0x2
DP_AUX_I2C_MOT = 0x4
DP_DPCD_REV = 0x000
DP_SET_POWER = 0x600
DP_EDP_DPCD_REV = 0x700
I915_FAKE_EDID = bytes(
    [
        0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00,
        0x31, 0xD8, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x05, 0x16, 0x01, 0x03, 0x80, 0x10, 0x09, 0x78,
        0x0A, 0xEE, 0x91, 0xA3, 0x54, 0x4C, 0x99, 0x26,
        0x0F, 0x50, 0x54, 0x00, 0x00, 0x00, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x64, 0x19,
        0x00, 0x40, 0x41, 0x00, 0x26, 0x30, 0x18, 0x88,
        0x36, 0x00, 0xA0, 0x5A, 0x00, 0x00, 0x00, 0x18,
        0x00, 0x00, 0x00, 0xFC, 0x00, 0x46, 0x53, 0x43,
        0x20, 0x49, 0x6E, 0x74, 0x65, 0x6C, 0x0A, 0x20,
        0x20, 0x00, 0x00, 0x00, 0xFD, 0x00, 0x3B, 0x3D,
        0x1E, 0x46, 0x0F, 0x00, 0x0A, 0x20, 0x20, 0x20,
        0x20, 0x20, 0x20, 0x00, 0x00, 0x00, 0x10, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x43,
    ]
)
I915_PLANE_REG_BASES = {
    "ctl": 0x70180,
    "stride": 0x70188,
    "pos": 0x7018C,
    "size": 0x70190,
    "surf": 0x7019C,
    "offset": 0x701A4,
}


def make_i915_plane_regs():
    regs = {}
    for pipe in range(4):
        for plane in range(4):
            for name, base in I915_PLANE_REG_BASES.items():
                regs[base + pipe * 0x1000 + plane * 0x100] = (pipe, plane, name)
    return regs


I915_PLANE_REGS = make_i915_plane_regs()


def make_i915_dsb_regs():
    regs = {}
    for pipe in range(4):
        for dsb_id in range(I915_DSB_ID_COUNT):
            base = I915_DSB_BASE + pipe * I915_DSB_PIPE_STRIDE + dsb_id * I915_DSB_ID_STRIDE
            regs[base + I915_DSB_HEAD_OFF] = (pipe, dsb_id, "head")
            regs[base + I915_DSB_TAIL_OFF] = (pipe, dsb_id, "tail")
            regs[base + I915_DSB_CTRL_OFF] = (pipe, dsb_id, "ctrl")
    return regs


I915_DSB_REGS = make_i915_dsb_regs()
AMDGPU_BAR5_CONFIG_MEMSIZE = 0x150A * 4
AMDGPU_BAR5_MC_VM_FB_LOCATION = 0x809 * 4
AMDGPU_BAR5_MC_SHARED_CHMAP = 0x801 * 4
AMDGPU_BAR5_MC_ARB_RAMCFG = 0x9D8 * 4
AMDGPU_BAR5_MC_SEQ_MISC0 = 0xA80 * 4
AMDGPU_BAR5_IH_RB_CNTL = 0xE30 * 4
AMDGPU_BAR5_IH_RB_BASE = 0xE31 * 4
AMDGPU_BAR5_IH_RB_RPTR = 0xE32 * 4
AMDGPU_BAR5_IH_RB_WPTR = 0xE33 * 4
AMDGPU_BAR5_IH_RB_WPTR_ADDR_HI = 0xE34 * 4
AMDGPU_BAR5_IH_RB_WPTR_ADDR_LO = 0xE35 * 4
AMDGPU_BAR5_GRBM_STATUS2 = 0x2002 * 4
# Polaris SMU mailbox registers (byte offsets within BAR5):
AMDGPU_BAR5_SMC_MESSAGE_0 = 0x94 * 4   # 0x250 — kernel writes message ID here
AMDGPU_BAR5_SMC_RESP_0    = 0x95 * 4   # 0x254 — kernel polls for response
AMDGPU_BAR5_SMC_MSG_ARG_0 = 0x96 * 4   # 0x258 — message parameter / result
AMDGPU_BAR5_SRBM_GFX_CNTL = 0x391 * 4
AMDGPU_BAR5_CP_RB0_BASE = 0x3040 * 4
AMDGPU_BAR5_CP_RB0_BASE_HI = 0x30B1 * 4
AMDGPU_BAR5_CP_RB0_CNTL = 0x3041 * 4
AMDGPU_BAR5_CP_RB0_RPTR_ADDR = 0x3043 * 4
AMDGPU_BAR5_CP_RB0_RPTR_ADDR_HI = 0x3044 * 4
AMDGPU_BAR5_CP_RB0_WPTR = 0x3045 * 4
AMDGPU_BAR5_CP_RB_DOORBELL_CONTROL = 0x3059 * 4
AMDGPU_BAR5_CP_RB0_RPTR = 0x21C0 * 4
AMDGPU_BAR5_CP_MQD_BASE_ADDR = 0x3245 * 4
AMDGPU_BAR5_CP_HQD_ACTIVE = 0x3247 * 4
AMDGPU_BAR5_CP_HQD_PQ_BASE = 0x324D * 4
AMDGPU_BAR5_CP_HQD_PQ_BASE_HI = 0x324E * 4
AMDGPU_BAR5_CP_HQD_PQ_RPTR = 0x324F * 4
AMDGPU_BAR5_CP_HQD_PQ_RPTR_REPORT_ADDR = 0x3250 * 4
AMDGPU_BAR5_CP_HQD_PQ_RPTR_REPORT_ADDR_HI = 0x3251 * 4
AMDGPU_BAR5_CP_HQD_PQ_WPTR_POLL_ADDR = 0x3252 * 4
AMDGPU_BAR5_CP_HQD_PQ_WPTR_POLL_ADDR_HI = 0x3253 * 4
AMDGPU_BAR5_CP_HQD_PQ_DOORBELL_CONTROL = 0x3254 * 4
AMDGPU_BAR5_CP_HQD_PQ_WPTR = 0x3255 * 4
AMDGPU_BAR5_CP_HQD_PQ_CONTROL = 0x3256 * 4
AMDGPU_BAR5_CP_HQD_DEQUEUE_REQUEST = 0x325D * 4
AMDGPU_BAR5_SCRATCH_REG0 = 0xC040 * 4
AMDGPU_RING_TEST_INITIAL = 0xCAFEDEAD
AMDGPU_RING_TEST_DONE = 0xDEADBEEF
AMDGPU_GART_START = 0x000000FF00000000
AMDGPU_GART_SIZE = 256 * 1024 * 1024
# GART table sits at the top of VRAM, 512KB below the VRAM ceiling. The
# placement depends on AMDGPU_VRAM_MB so this is now an *instance* attribute,
# but the module-level constant is kept for the 16MB default and as a fallback
# in code paths that haven't been refactored to use the dynamic value.
AMDGPU_GART_TABLE_VRAM = 0x00F80000
AMDGPU_GART_TABLE_SIZE = 0x80000  # 512KB — enough for 256MB / 4KB page entries
AMDGPU_GPU_PAGE_SIZE = 4096
AMDGPU_PTE_VALID = 1 << 0
AMDGPU_PTE_ADDR_MASK = 0x0000FFFFFFFFF000

AMDGPU_SDMA_INSTANCE_COUNT = 2
AMDGPU_SDMA_STRIDE = 0x200 * 4
AMDGPU_SDMA_RB_CNTL = 0x3480 * 4
AMDGPU_SDMA_RB_BASE = 0x3481 * 4
AMDGPU_SDMA_RB_BASE_HI = 0x3482 * 4
AMDGPU_SDMA_RB_RPTR = 0x3483 * 4
AMDGPU_SDMA_RB_WPTR = 0x3484 * 4
AMDGPU_SDMA_DOORBELL = 0x3492 * 4
AMDGPU_SDMA_RB_ENABLE = 1 << 0
AMDGPU_SDMA_RB_SIZE_MASK = 0x3E
AMDGPU_SDMA_RB_SIZE_SHIFT = 1
AMDGPU_SDMA_DOORBELL_OFFSET_MASK = 0x1FFFFF
AMDGPU_SDMA_DOORBELL_ENABLE = 1 << 28
AMDGPU_SDMA_OP_NOP = 0
AMDGPU_SDMA_OP_COPY = 1
AMDGPU_SDMA_OP_WRITE = 2
AMDGPU_SDMA_OP_INDIRECT = 4
AMDGPU_SDMA_OP_FENCE = 5
AMDGPU_SDMA_OP_TRAP = 6
AMDGPU_SDMA_OP_POLL_REGMEM = 8
AMDGPU_SDMA_OP_CONST_FILL = 11
AMDGPU_SDMA_OP_GEN_PTEPDE = 12
AMDGPU_SDMA_OP_SRBM_WRITE = 14
AMDGPU_SDMA_SUBOP_COPY_LINEAR = 0
AMDGPU_SDMA_SUBOP_WRITE_LINEAR = 0
AMDGPU_SDMA_COPY_COUNT_MASK = 0x003FFFFF
AMDGPU_SDMA_WRITE_COUNT_MASK = 0x003FFFFF
AMDGPU_SDMA_CONST_FILL_COUNT_MASK = 0x003FFFFF
AMDGPU_SDMA_INDIRECT_SIZE_MASK = 0x000FFFFF

AMDGPU_GFX_RB_SIZE_MASK = 0x3F
AMDGPU_GFX_DOORBELL_OFFSET_MASK = 0x7FFFFC
AMDGPU_GFX_DOORBELL_ENABLE = 1 << 30
AMDGPU_GFX_PACKET2 = 2
AMDGPU_GFX_PACKET3 = 3
AMDGPU_GFX_PACKET3_NOP = 0x10
AMDGPU_GFX_PACKET3_SET_BASE = 0x11
AMDGPU_GFX_PACKET3_CLEAR_STATE = 0x12
AMDGPU_GFX_PACKET3_DISPATCH_DIRECT = 0x15
AMDGPU_GFX_PACKET3_COND_EXEC = 0x22
AMDGPU_GFX_PACKET3_CONTEXT_CONTROL = 0x28
AMDGPU_GFX_PACKET3_INDIRECT_BUFFER_CONST = 0x31
AMDGPU_GFX_PACKET3_WRITE_DATA = 0x37
AMDGPU_GFX_PACKET3_WAIT_REG_MEM = 0x3C
AMDGPU_GFX_PACKET3_INDIRECT_BUFFER = 0x3F
AMDGPU_GFX_PACKET3_COPY_DATA = 0x40
AMDGPU_GFX_PACKET3_PFP_SYNC_ME = 0x42
AMDGPU_GFX_PACKET3_SURFACE_SYNC = 0x43
AMDGPU_GFX_PACKET3_EVENT_WRITE = 0x46
AMDGPU_GFX_PACKET3_EVENT_WRITE_EOP = 0x47
AMDGPU_GFX_PACKET3_RELEASE_MEM = 0x49
AMDGPU_GFX_PACKET3_PREAMBLE_CNTL = 0x4A
AMDGPU_GFX_PACKET3_ACQUIRE_MEM = 0x58
AMDGPU_GFX_PACKET3_SET_CONFIG_REG = 0x68
AMDGPU_GFX_PACKET3_SET_CONTEXT_REG = 0x69
AMDGPU_GFX_PACKET3_SET_SH_REG = 0x76
AMDGPU_GFX_PACKET3_SET_UCONFIG_REG = 0x79
AMDGPU_GFX_PACKET3_SWITCH_BUFFER = 0x8B
AMDGPU_GFX_PACKET3_SET_RESOURCES = 0xA0
AMDGPU_GFX_PACKET3_MAP_QUEUES = 0xA2
AMDGPU_GFX_PACKET3_UNMAP_QUEUES = 0xA3
AMDGPU_GFX_PACKET3_QUERY_STATUS = 0xA4
AMDGPU_GFX_PACKET3_DISPATCH_DIRECT = 0x15
AMDGPU_GFX_PACKET3_DISPATCH_INDIRECT = 0x16
# Polaris VI compute SH register dword offsets (relative to the SET_SH_REG
# base at 0x2C00). The set-reg handler already stashes these in BAR5; the
# dispatch decoder reads them back to find the shader VA and per-thread
# resource descriptors.
AMDGPU_BAR5_COMPUTE_NUM_THREAD_X = 0x2E07 * 4
AMDGPU_BAR5_COMPUTE_NUM_THREAD_Y = 0x2E08 * 4
AMDGPU_BAR5_COMPUTE_NUM_THREAD_Z = 0x2E09 * 4
AMDGPU_BAR5_COMPUTE_PGM_LO       = 0x2E0C * 4
AMDGPU_BAR5_COMPUTE_PGM_HI       = 0x2E0D * 4
AMDGPU_BAR5_COMPUTE_PGM_RSRC1    = 0x2E12 * 4
AMDGPU_BAR5_COMPUTE_PGM_RSRC2    = 0x2E13 * 4
AMDGPU_BAR5_COMPUTE_USER_DATA_0  = 0x2E40 * 4
AMDGPU_GFX_WRITE_DATA_DST_REGISTER = 0
AMDGPU_GFX_WRITE_DATA_DST_MEMORY_SYNC = 1
AMDGPU_GFX_WRITE_DATA_DST_TC_L2 = 2
AMDGPU_GFX_WRITE_DATA_DST_MEMORY_ASYNC = 5
AMDGPU_HQD_PQ_QUEUE_SIZE_MASK = 0x3F
AMDGPU_HQD_DOORBELL_OFFSET_MASK = 0x7FFFFC
AMDGPU_HQD_DOORBELL_ENABLE = 1 << 30
AMDGPU_DOORBELL_KIQ = 0x000
AMDGPU_DOORBELL_MEC_RING0 = 0x010
AMDGPU_DOORBELL_GFX_RING0 = 0x020
AMDGPU_DOORBELL_MEC_RING_COUNT = 8
AMDGPU_IH_RB_ENABLE = 1 << 0
AMDGPU_IH_RB_SIZE_MASK = 0x3E
AMDGPU_IH_RB_SIZE_SHIFT = 1
AMDGPU_IH_WPTR_MASK = 0x3FFFC
AMDGPU_IV_SRCID_CP_END_OF_PIPE = 0xB5
AMDGPU_IV_SRCID_SDMA_TRAP = 0xE0
AMDGPU_VI_MQD_PQ_BASE_LO = 136
AMDGPU_VI_MQD_PQ_BASE_HI = 137
AMDGPU_VI_MQD_PQ_RPTR = 138
AMDGPU_VI_MQD_PQ_RPTR_REPORT_ADDR_LO = 139
AMDGPU_VI_MQD_PQ_RPTR_REPORT_ADDR_HI = 140
AMDGPU_VI_MQD_PQ_WPTR_POLL_ADDR_LO = 141
AMDGPU_VI_MQD_PQ_WPTR_POLL_ADDR_HI = 142
AMDGPU_VI_MQD_PQ_DOORBELL_CONTROL = 143
AMDGPU_VI_MQD_PQ_WPTR = 144
AMDGPU_VI_MQD_PQ_CONTROL = 145
AMDGPU_VI_MQD_READ_SIZE = (AMDGPU_VI_MQD_PQ_CONTROL + 1) * 4


def put_u16(buf, off, value):
    struct.pack_into("<H", buf, off, value & 0xFFFF)


def put_u32(buf, off, value):
    struct.pack_into("<I", buf, off, value & 0xFFFFFFFF)


def put_u64(buf, off, value):
    struct.pack_into("<Q", buf, off, value & 0xFFFFFFFFFFFFFFFF)


def get_u32(buf, off):
    return struct.unpack_from("<I", buf, off)[0]


def sample_checksum(buf, start, length):
    end = min(len(buf), start + length)
    step = max(4, length // 4096)
    step -= step % 4
    if step <= 0:
        step = 4
    total = 0
    nonzero = 0
    off = start
    while off + 4 <= end:
        value = get_u32(buf, off)
        total = (total + value) & 0xFFFFFFFF
        if value != 0:
            nonzero += 1
        off += step
    return total, nonzero


def write_ppm(path, buf, width, height, stride):
    with open(path, "wb") as out:
        out.write(f"P6\n{width} {height}\n255\n".encode("ascii"))
        for y in range(height):
            row = FB_OFFSET + y * stride
            for x in range(width):
                value = get_u32(buf, row + x * 4)
                out.write(bytes([(value >> 16) & 0xFF, (value >> 8) & 0xFF, value & 0xFF]))


class VfioUserFakeGpu:
    def __init__(self, args):
        self.args = args
        self.sock_path = args.socket
        # Auto-grow BAR0 to cover the configured VRAM if the user gave a small
        # explicit --size. Linux places the GART table at vram_top - 512KB and
        # expects to be able to read PTEs from there via the BAR0 (kernel-side
        # VRAM aperture); if BAR0 is smaller than VRAM the GART lookups fall
        # off the end.
        if args.amdgpu_polaris_shim:
            vram_bytes = args.amdgpu_vram_mb * 1024 * 1024
            if args.size < vram_bytes:
                args.size = vram_bytes
        self.bar_sizes = {
            VFIO_PCI_BAR0_REGION_INDEX: args.size,
            1: args.bar1_size,
            2: args.bar2_size,
            3: args.bar3_size,
            4: args.bar4_size,
            5: args.bar5_size,
        }
        self.bar_size = self.bar_sizes[VFIO_PCI_BAR0_REGION_INDEX]
        # GART table offset within BAR0 = top of VRAM - GART table size.
        self.amdgpu_gart_table_off = (
            args.amdgpu_vram_mb * 1024 * 1024 - AMDGPU_GART_TABLE_SIZE
        )
        self.width = args.width
        self.height = args.height
        self.stride = args.width * 4
        self.fb_size = self.stride * args.height
        if FB_OFFSET + self.fb_size > self.bar_size:
            raise SystemExit("framebuffer does not fit in BAR0")

        self.bars = {
            index: bytearray(size)
            for index, size in self.bar_sizes.items()
            if size > 0
        }
        self.bar = self.bars[VFIO_PCI_BAR0_REGION_INDEX]
        self.config = bytearray(4096)
        self.buf = bytearray()
        self.conn = None
        self.next_server_msg_id = 0x8000
        self.pending_fds = []
        self.saw_flush = False
        self.saw_pixels = False
        self.last_checksum = 0
        self.last_nonzero = 0
        self.flush_count = 0
        self.config_bar0 = 0
        self.config_bars = [0, 0, 0, 0, 0, 0]
        self.trace_count = 0
        self.trace_last = None
        self.trace_repeat = 0
        self.irq_eventfds = {}
        self.dma_maps = []
        self.i915_forcewake_ack = {}
        self.i915_reset_ctl = {}
        self.i915_aux_edid_offset = 0
        self.i915_aux_edid_segment = 0
        self.i915_ggtt = {}
        self.i915_planes = {}
        self.i915_ggtt_log_count = 0
        self.i915_plane_log_count = 0
        self.i915_dsb_log_count = 0
        self.i915_fb_write_weak_log_count = 0
        self.i915_dsb_exec_stack = set()
        self.i915_scanout_logged = False
        self.amdgpu_pending_scratch_test = False
        self.amdgpu_scratch_test_count = 0
        self.amdgpu_gart_pte_log_count = 0
        self.amdgpu_gart_miss_log = set()
        self.amdgpu_dma_log_count = 0
        self.amdgpu_sdma = [
            {
                "rb_cntl": 0,
                "base_lo": 0,
                "base_hi": 0,
                "rptr_dw": 0,
                "wptr_dw": 0,
                "doorbell": 0,
            }
            for _ in range(AMDGPU_SDMA_INSTANCE_COUNT)
        ]
        self.amdgpu_gfx = {
            "rb_cntl": 0,
            "base_lo": 0,
            "base_hi": 0,
            "rptr_dw": 0,
            "wptr_dw": 0,
            "rptr_addr_lo": 0,
            "rptr_addr_hi": 0,
            "doorbell": 0,
        }
        self.amdgpu_srbm = {"me": 0, "pipe": 0, "queue": 0, "vmid": 0}
        # VMID for the currently-processing IB (set by INDIRECT_BUFFER); drives
        # the per-VM page-table walker fallback in _amdgpu_gpu_read.
        self.amdgpu_current_vmid = 0
        self.amdgpu_vm_miss_log = set()
        self.amdgpu_hqd = {}
        self.amdgpu_hqd_by_doorbell = {}
        self.amdgpu_doorbell_log = set()
        self.amdgpu_ih = {
            "cntl": 0,
            "base": 0,
            "rptr": 0,
            "wptr": 0,
            "wptr_addr_lo": 0,
            "wptr_addr_hi": 0,
        }
        self._init_config()
        self._init_bar()

    def _init_config(self):
        put_u16(self.config, 0x00, self.args.vendor)
        put_u16(self.config, 0x02, self.args.device)
        put_u16(self.config, 0x04, 0x0006)
        put_u16(self.config, 0x06, PCI_STATUS_CAP_LIST if self.args.pci_msi_cap else 0)
        self.config[0x08] = 1
        self.config[0x09] = 0
        self.config[0x0A] = 0
        self.config[0x0B] = 0x03
        self.config[0x0E] = 0
        put_u16(self.config, 0x2C, self.args.vendor)
        put_u16(self.config, 0x2E, self.args.device)
        if self.args.i915_ack_forcewake:
            self._init_i915_config_defaults()
        if self.args.pci_msi_cap:
            self._init_msi_capability()

    def _init_msi_capability(self):
        self.config[0x34] = PCI_MSI_CAP_OFFSET
        self.config[PCI_MSI_CAP_OFFSET] = PCI_CAP_ID_MSI
        # AMD path: cap chain is MSI → MSI-X → PCIe Express. MSI-X comes
        # first so Linux's pci_alloc_irq_vectors picks it up; PCIe last for
        # the kfd atomic-op DEVCAP2 bits.
        if self.args.amdgpu_polaris_shim:
            self.config[PCI_MSI_CAP_OFFSET + 1] = PCI_MSIX_CAP_OFFSET
        else:
            self.config[PCI_MSI_CAP_OFFSET + 1] = 0
        put_u16(self.config, PCI_MSI_CAP_OFFSET + 2, PCI_MSI_FLAGS_64BIT)
        if self.args.amdgpu_polaris_shim:
            self._init_msix_capability()
            self._init_pcie_capability()

    def _init_msix_capability(self):
        """MSI-X capability — points the kernel at a table in BAR5."""
        off = PCI_MSIX_CAP_OFFSET
        self.config[off + 0] = PCI_CAP_ID_MSIX
        self.config[off + 1] = PCIE_CAP_OFFSET  # next → PCIe cap
        # Control register: low 11 bits = table_size - 1, no mask, disabled
        # at startup (kernel sets enable bit later).
        put_u16(self.config, off + 2, (PCI_MSIX_NUM_VECTORS - 1) & 0x7FF)
        # Table offset (upper 29 bits) | BAR index (low 3 bits)
        put_u32(self.config, off + 4, PCI_MSIX_TABLE_OFFSET | PCI_MSIX_TABLE_BAR)
        put_u32(self.config, off + 8, PCI_MSIX_PBA_OFFSET | PCI_MSIX_TABLE_BAR)

    def _init_pcie_capability(self):
        """Minimal PCIe Express capability advertising atomic-op support.

        Linux's pci_enable_atomic_ops_to_root() reads DEVCAP2 (offset 0x24 in
        the PCIe cap structure) and checks the completer-support bits. Without
        these bits set the kernel skips kfd init with 'PCI rejects atomics'.
        """
        off = PCIE_CAP_OFFSET
        self.config[off + 0] = PCI_CAP_ID_EXP
        # End of cap chain (MSI → MSI-X → PCIe → 0).
        self.config[off + 1] = 0
        # PCIe Capabilities Register at off+2: version=2, type=Endpoint (0)
        put_u16(self.config, off + 2, 0x0002)
        # DEVCAP at off+4..7, DEVCTL/DEVSTA at off+8..11
        # LNKCAP at off+12..15: max speed gen3 (3), width x16, no ASPM
        put_u32(self.config, off + 12, (3 << 0) | (16 << 4))
        # LNKCTL at off+16, LNKSTA at off+18: link is up, gen3 x16
        put_u16(self.config, off + 18, (3 << 0) | (16 << 4))
        # DEVCAP2 at off+36: advertise 32/64/128-bit atomic-op completer +
        # AtomicOp routing.
        put_u32(
            self.config,
            off + 36,
            PCI_EXP_DEVCAP2_ATOMIC_ROUTE
            | PCI_EXP_DEVCAP2_ATOMIC_COMP32
            | PCI_EXP_DEVCAP2_ATOMIC_COMP64
            | PCI_EXP_DEVCAP2_ATOMIC_COMP128,
        )

    def _init_i915_config_defaults(self):
        # Gen8+ i915 reads the GGC/GGMS field from PCI config offset 0x50
        # to size the BAR0 GGTT page-table window.
        put_u16(self.config, I915_GGC_CONFIG, I915_GGC_GGMS_8M)

    def _init_bar(self):
        put_u32(self.bar, REG_MAGIC, MAGIC)
        put_u32(self.bar, REG_VERSION, VERSION)
        put_u64(self.bar, REG_FB_BASE, FB_OFFSET)
        put_u64(self.bar, REG_FB_SIZE, self.fb_size)
        put_u32(self.bar, REG_WIDTH, self.width)
        put_u32(self.bar, REG_HEIGHT, self.height)
        put_u32(self.bar, REG_STRIDE, self.stride)
        put_u32(self.bar, REG_FORMAT, 1)
        put_u32(self.bar, REG_CONTROL, 1)
        if self.args.i915_ack_forcewake:
            self._init_i915_probe_defaults()
        if self.args.amdgpu_polaris_shim:
            self._init_amdgpu_polaris_defaults()

    def _init_i915_probe_defaults(self):
        for off, value in I915_PROBE_DEFAULTS.items():
            if off + 4 <= len(self.bar):
                put_u32(self.bar, off, value)

    # ---- Polaris SMU/PowerPlay shim ----
    # The Polaris SMU is accessed via SMC indirect register pairs. Each pair
    # is (INDEX, DATA) where the kernel writes a 32-bit SMC RAM address to
    # INDEX then reads/writes DATA. Polaris VI uses several such pairs:
    #   byte 0x6b0/0x6b4   -- SMC_IND_INDEX_11/DATA_11 (polling: RCU_UC_EVENTS,
    #                          FIRMWARE_FLAGS, SMU thermal counters, etc.)
    #   byte 0x28c8/0x28cc -- SMC_IND_INDEX_0/DATA_0  (bulk firmware upload)
    # Each polled SMC RAM register normally reflects SMU firmware state; we
    # synthesize "ready" values for the boot-done polls and accept writes for
    # everything else.
    _AMDGPU_SMC_IND_PAIRS = [
        (0x6B0, 0x6B4),
        (0x28C8, 0x28CC),
    ]
    # SMC RAM addresses the kernel polls during polaris10_start_smu. For each
    # we return a value that satisfies the kernel's "wait_for_unequal(0)" and
    # "wait_for_equal(bit_set)" checks (all-ones works for both).
    _AMDGPU_SMC_READY = {
        0x80000004,  # ixRCU_UC_EVENTS (boot_seq_done set)
        0xC0000004,  # ixFIRMWARE_FLAGS (INTERRUPTS_ENABLED set)
        0x80000370,  # SMU thermal / status reg observed in polaris probe
        0xE00030A4,  # SMU clock / current_pstate observed in polaris probe
        0xC01000C4,  # SMU mailbox response observed in polaris probe
    }

    def _amdgpu_smu_handle_message(self, msg):
        """Kernel just sent SMU message `msg` via mmSMC_MESSAGE_0. Re-arm the
        response register to 1 ("OK") so the kernel's wait loop succeeds.

        For sensor query messages, we could optionally write a synthetic
        result to mmSMC_MSG_ARG_0 — left as a TODO until userspace actually
        exercises INFO_SENSOR with PowerPlay enabled.
        """
        bar5 = self.bars.get(5)
        if bar5 is None or AMDGPU_BAR5_SMC_RESP_0 + 4 > len(bar5):
            return
        put_u32(bar5, AMDGPU_BAR5_SMC_RESP_0, 1)
        # If this is a sensor / clock query, parameter ARG_0 normally carries
        # the result. Provide plausible defaults for the most common queries.
        # Polaris SMU message IDs (subset, from kernel sources):
        #   0x07 = SetMinDeepSleepDcefclk  (no return)
        #   0x14 = GetMaxDpmFreq           (frequency in 10 KHz, ARG_0)
        #   0x1f = GetTemperature          (deg C, ARG_0)
        msg_id = msg & 0xFFFF
        arg_response = {
            0x14: 100000,   # 1000 MHz default
            0x1F: 45,       # 45 °C ambient
        }.get(msg_id)
        if arg_response is not None and AMDGPU_BAR5_SMC_MSG_ARG_0 + 4 <= len(bar5):
            put_u32(bar5, AMDGPU_BAR5_SMC_MSG_ARG_0, arg_response)

    def _amdgpu_smu_handle_index_write(self, port_byte_off, data_byte_off, value):
        """Kernel just selected SMC RAM address `value` via this index port.
        Pre-populate the corresponding DATA register so any subsequent read
        returns a 'SMU is ready' synthetic value (0xFFFFFFFF) for known boot
        indicators, or 0 for unknown addresses (default Polaris behavior)."""
        bar5 = self.bars.get(5)
        if bar5 is None or data_byte_off + 4 > len(bar5):
            return
        # Default: zero. SMU firmware uploads (port 0x28c8) want zeros so
        # the kernel's verify-read doesn't see stale state.
        synthetic = 0
        if value in self._AMDGPU_SMC_READY:
            synthetic = 0xFFFFFFFF
        elif port_byte_off == 0x6B0:
            # For any address polled via the runtime IND port (0x6b0/0x6b4),
            # default to "ready" so SMU thermal / DPM queries don't spin.
            synthetic = 0xFFFFFFFF
        put_u32(bar5, data_byte_off, synthetic)
        # Remember the last selected address per port — useful for SMU
        # mailbox emulation later (responses depend on which message reg
        # the kernel writes to via DATA).
        if not hasattr(self, "_amdgpu_smu_last_index"):
            self._amdgpu_smu_last_index = {}
        self._amdgpu_smu_last_index[port_byte_off] = value

    def _init_amdgpu_polaris_defaults(self):
        bar = self.bars.get(5)
        if bar is None:
            return
        vram_mb = self.args.amdgpu_vram_mb
        fb_top = max(0, (vram_mb // 16) - 1)
        defaults = {
            # gmc_v8_0 treats CONFIG_MEMSIZE as megabytes.
            AMDGPU_BAR5_CONFIG_MEMSIZE: vram_mb,
            # FB base/top are in 16MB units. Keep VRAM at GPU address zero.
            AMDGPU_BAR5_MC_VM_FB_LOCATION: (fb_top << 16),
            # Eight channels and 64-bit channel size gives a plausible width.
            AMDGPU_BAR5_MC_SHARED_CHMAP: (3 << 12),
            AMDGPU_BAR5_MC_ARB_RAMCFG: (1 << 8),
            # Polaris MC firmware load waits for bit 7 as training-complete.
            AMDGPU_BAR5_MC_SEQ_MISC0: (1 << 7),
            # gfx_v8_0 idle checks expect STATUS2 to have ME0 pipe1 space.
            AMDGPU_BAR5_GRBM_STATUS2: 0x8,
            # Polaris SMU mailbox response register (mmSMC_RESP_0, dword 0x95)
            # — smu7_send_msg_to_smc polls this for != 0 before sending a new
            # command, and again after for the result. Init to 1 ("OK"); the
            # write hook below resets it to 1 after each message.
            AMDGPU_BAR5_SMC_RESP_0: 1,
        }
        for off, value in defaults.items():
            if off + 4 <= len(bar):
                put_u32(bar, off, value)

    def serve(self):
        try:
            os.unlink(self.sock_path)
        except FileNotFoundError:
            pass

        listener = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        listener.bind(self.sock_path)
        listener.listen(1)
        listener.settimeout(self.args.timeout)
        print(f"[vfio-fakegpu] listening {self.sock_path}", flush=True)
        try:
            conn, _ = listener.accept()
        except socket.timeout:
            print("[vfio-fakegpu] no client connected before timeout", flush=True)
            listener.close()
            self._finish()
            return 1
        print("[vfio-fakegpu] client connected", flush=True)
        self.conn = conn
        deadline = time.monotonic() + self.args.timeout
        try:
            while time.monotonic() < deadline:
                msg = self._recv_message(conn)
                if msg is None:
                    break
                msg_id, cmd, flags, _error, payload, fds = msg
                self._handle(conn, msg_id, cmd, flags, payload, fds)
                if self.args.exit_on_pass and self._passed():
                    break
        finally:
            self._finish()
            self.conn = None
            self._close_fds(self.pending_fds)
            self._close_fds(list(self.irq_eventfds.values()))
            self._close_dma_maps()
            conn.close()
            listener.close()

        return 0 if self._passed() else 1

    def _recv_message(self, conn):
        while len(self.buf) < HDR_SIZE:
            if not self._recv_chunk(conn):
                return None

        msg_id, cmd, msg_size, flags, err = HDR.unpack(self.buf[:HDR_SIZE])
        if msg_size < HDR_SIZE or msg_size > self.args.max_message:
            raise RuntimeError(f"bad vfio-user message size {msg_size}")

        while len(self.buf) < msg_size:
            if not self._recv_chunk(conn):
                return None

        payload = bytes(self.buf[HDR_SIZE:msg_size])
        del self.buf[:msg_size]
        fds = self.pending_fds
        self.pending_fds = []
        return msg_id, cmd, flags, err, payload, fds

    def _recv_chunk(self, conn):
        data, anc, _msg_flags, _addr = conn.recvmsg(
            self.args.max_message,
            socket.CMSG_SPACE(self.args.max_fds * array.array("i").itemsize),
        )
        if not data:
            return False
        self.buf.extend(data)
        for level, ctype, cdata in anc:
            if level == socket.SOL_SOCKET and ctype == socket.SCM_RIGHTS:
                fds = array.array("i")
                fds.frombytes(cdata[: len(cdata) - (len(cdata) % fds.itemsize)])
                self.pending_fds.extend(fds.tolist())
        return True

    def _reply(self, conn, msg_id, cmd, payload=b"", error=0):
        flags = VFIO_USER_F_REPLY
        if error:
            flags |= VFIO_USER_F_ERROR
            payload = b""
        header = HDR.pack(msg_id, cmd, HDR_SIZE + len(payload), flags, error)
        conn.sendall(header + payload)

    def _client_request(self, cmd, payload):
        if self.conn is None:
            raise OSError(errno.ENOTCONN, "no vfio-user client")
        msg_id = self.next_server_msg_id
        self.next_server_msg_id = ((self.next_server_msg_id + 1) & 0xFFFF) or 0x8000
        header = HDR.pack(msg_id, cmd, HDR_SIZE + len(payload), 0, 0)
        self.conn.sendall(header + payload)

        while True:
            msg = self._recv_message(self.conn)
            if msg is None:
                raise OSError(errno.EIO, "client disconnected")
            got_id, got_cmd, got_flags, got_error, got_payload, got_fds = msg
            if got_id == msg_id and got_cmd == cmd and (got_flags & VFIO_USER_F_REPLY):
                self._close_fds(got_fds)
                if got_flags & VFIO_USER_F_ERROR:
                    raise OSError(got_error or errno.EIO, "client request failed")
                return got_payload
            self._handle(self.conn, got_id, got_cmd, got_flags, got_payload, got_fds)

    def _handle(self, conn, msg_id, cmd, flags, payload, fds):
        no_reply = (flags & VFIO_USER_F_NO_REPLY) != 0
        try:
            if cmd == VFIO_USER_VERSION:
                reply = self._handle_version(payload)
            elif cmd == VFIO_USER_DMA_MAP:
                reply = self._handle_dma_map(payload, fds)
                fds = []
            elif cmd == VFIO_USER_DMA_UNMAP:
                reply = self._handle_dma_unmap(payload)
            elif cmd == VFIO_USER_DEVICE_GET_INFO:
                reply = struct.pack(
                    "<IIII",
                    16,
                    VFIO_DEVICE_FLAGS_RESET | VFIO_DEVICE_FLAGS_PCI,
                    VFIO_PCI_NUM_REGIONS,
                    VFIO_PCI_NUM_IRQS,
                )
            elif cmd == VFIO_USER_DEVICE_GET_REGION_INFO:
                reply = self._handle_region_info(payload)
            elif cmd == VFIO_USER_DEVICE_GET_REGION_IO_FDS:
                reply = self._handle_region_io_fds(payload)
            elif cmd == VFIO_USER_DEVICE_GET_IRQ_INFO:
                reply = self._handle_irq_info(payload)
            elif cmd == VFIO_USER_DEVICE_SET_IRQS:
                reply = self._handle_set_irqs(payload, fds)
                fds = []
            elif cmd == VFIO_USER_REGION_READ:
                reply = self._handle_region_read(payload)
            elif cmd == VFIO_USER_REGION_WRITE:
                reply = self._handle_region_write(payload)
            elif cmd == VFIO_USER_DEVICE_RESET:
                self._reset_bars()
                reply = b""
            elif cmd == VFIO_USER_REGION_WRITE_MULTI:
                raise OSError(errno.ENOTSUP, os.strerror(errno.ENOTSUP))
            else:
                raise OSError(errno.ENOTSUP, os.strerror(errno.ENOTSUP))

            if not no_reply:
                self._reply(conn, msg_id, cmd, reply)
        except OSError as ex:
            self._close_fds(fds)
            if not no_reply:
                self._reply(conn, msg_id, cmd, error=ex.errno or errno.EIO)

    def _handle_version(self, payload):
        major = 0
        minor = 0
        if len(payload) >= 4:
            major, minor = struct.unpack_from("<HH", payload, 0)
        print(f"[vfio-fakegpu] version {major}.{minor}", flush=True)
        return struct.pack("<HH", major, minor) + b'{"capabilities":{}}\x00'

    def _handle_dma_map(self, payload, fds):
        owned_fds = list(fds)
        try:
            if len(payload) < 32:
                raise OSError(errno.EINVAL, "short dma map")
            argsz, flags, file_offset, address, size = struct.unpack_from(
                "<IIQQQ", payload, 0
            )
            if argsz < 32 or argsz > len(payload) or size == 0:
                raise OSError(errno.EINVAL, "bad dma map")
            for entry in self.dma_maps:
                if address < entry["address"] + entry["size"] and entry["address"] < address + size:
                    raise OSError(errno.EEXIST, "overlapping dma map")

            view = None
            view_delta = 0
            if owned_fds:
                fd = owned_fds.pop(0)
                page = mmap.ALLOCATIONGRANULARITY
                map_offset = file_offset - (file_offset % page)
                view_delta = file_offset - map_offset
                view_len = size + view_delta
                view = mmap.mmap(
                    fd,
                    view_len,
                    flags=mmap.MAP_SHARED,
                    prot=mmap.PROT_READ | mmap.PROT_WRITE,
                    offset=map_offset,
                )
                self._close_fds([fd])

            self.dma_maps.append(
                {
                    "address": address,
                    "size": size,
                    "flags": flags,
                    "mmap": view,
                    "delta": view_delta,
                }
            )
            if self.args.trace_access:
                mapped = "yes" if view is not None else "no"
                print(
                    f"[vfio-fakegpu] dma-map addr=0x{address:x} size=0x{size:x} "
                    f"off=0x{file_offset:x} flags=0x{flags:x} mmap={mapped}",
                    flush=True,
                )
            return b""
        finally:
            self._close_fds(owned_fds)

    def _handle_dma_unmap(self, payload):
        if len(payload) < 24:
            raise OSError(errno.EINVAL, "short dma unmap")
        argsz, _flags, address, size = struct.unpack_from("<IIQQ", payload, 0)
        if argsz < 24 or argsz > len(payload):
            raise OSError(errno.EINVAL, "bad dma unmap")
        if self.args.i915_scanout_sniff:
            self._i915_try_scanout_sample("dma-unmap")
        for index, entry in enumerate(self.dma_maps):
            if entry["address"] == address and entry["size"] == size:
                self._close_dma_map(entry)
                del self.dma_maps[index]
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] dma-unmap addr=0x{address:x} size=0x{size:x}",
                        flush=True,
                    )
                return payload[:argsz]
        raise OSError(errno.ENOENT, "unknown dma map")

    def _handle_region_info(self, payload):
        if len(payload) < 12:
            raise OSError(errno.EINVAL, "short region info")
        _argsz, _flags, index = struct.unpack_from("<III", payload, 0)
        flags = 0
        size = 0
        if 0 <= index < VFIO_PCI_BAR_REGION_COUNT:
            flags = VFIO_REGION_INFO_FLAG_READ | VFIO_REGION_INFO_FLAG_WRITE
            size = self.bar_sizes[index]
            if size == 0:
                flags = 0
        elif index == VFIO_PCI_CONFIG_REGION_INDEX:
            flags = VFIO_REGION_INFO_FLAG_READ | VFIO_REGION_INFO_FLAG_WRITE
            size = len(self.config)
        elif index in (VFIO_PCI_ROM_REGION_INDEX, VFIO_PCI_VGA_REGION_INDEX):
            size = 0
        else:
            raise OSError(errno.EINVAL, "bad region index")
        return struct.pack("<IIIIQQ", 32, flags, index, 0, size, 0)

    def _handle_region_io_fds(self, payload):
        if len(payload) < 12:
            raise OSError(errno.EINVAL, "short io fd info")
        _argsz, _flags, index = struct.unpack_from("<III", payload, 0)
        return struct.pack("<IIII", 16, 0, index, 0)

    def _handle_irq_info(self, payload):
        if len(payload) < 12:
            raise OSError(errno.EINVAL, "short irq info")
        _argsz, _flags, index = struct.unpack_from("<III", payload, 0)
        if index < 0 or index >= VFIO_PCI_NUM_IRQS:
            raise OSError(errno.EINVAL, "bad irq index")
        flags = 0
        count = 0
        if index == VFIO_PCI_INTX_IRQ_INDEX and self.args.irq_intx_count:
            flags = (
                VFIO_IRQ_INFO_EVENTFD
                | VFIO_IRQ_INFO_MASKABLE
                | VFIO_IRQ_INFO_AUTOMASKED
            )
            count = self.args.irq_intx_count
        elif index == VFIO_PCI_MSI_IRQ_INDEX and self.args.irq_msi_count:
            flags = VFIO_IRQ_INFO_EVENTFD | VFIO_IRQ_INFO_NORESIZE
            count = self.args.irq_msi_count
        elif index == VFIO_PCI_MSIX_IRQ_INDEX and self.args.amdgpu_polaris_shim:
            flags = VFIO_IRQ_INFO_EVENTFD | VFIO_IRQ_INFO_NORESIZE
            count = PCI_MSIX_NUM_VECTORS
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] irq-info index={index} flags=0x{flags:x} count={count}",
                flush=True,
            )
        return struct.pack("<IIII", 16, flags, index, count)

    def _handle_set_irqs(self, payload, fds):
        if len(payload) < 20:
            raise OSError(errno.EINVAL, "short irq set")
        argsz, flags, index, start, count = struct.unpack_from("<IIIII", payload, 0)
        if index < 0 or index >= VFIO_PCI_NUM_IRQS:
            raise OSError(errno.EINVAL, "bad irq index")
        if argsz < 20 or argsz > len(payload):
            raise OSError(errno.EINVAL, "bad irq set size")
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] irq-set index={index} start={start} "
                f"count={count} flags=0x{flags:x} fds={len(fds)}",
                flush=True,
            )

        if flags & VFIO_IRQ_SET_ACTION_TRIGGER:
            if count == 0:
                self._clear_irq_eventfds(index)
            elif flags & VFIO_IRQ_SET_DATA_EVENTFD:
                self._set_irq_eventfds(index, start, count, payload[20:argsz], fds)
            else:
                self._close_fds(fds)
        else:
            self._close_fds(fds)
        return b""

    def _set_irq_eventfds(self, index, start, count, data, fds):
        fd_iter = iter(fds)
        for i in range(count):
            subindex = start + i
            fd_num = 0 if fds else -1
            data_off = i * 4
            if data_off + 4 <= len(data):
                fd_num = struct.unpack_from("<i", data, data_off)[0]
            old = self.irq_eventfds.pop((index, subindex), None)
            if old is not None:
                self._close_fds([old])
            if fd_num < 0:
                continue
            try:
                self.irq_eventfds[(index, subindex)] = next(fd_iter)
            except StopIteration:
                pass
        self._close_fds(list(fd_iter))

    def _clear_irq_eventfds(self, index):
        stale = [
            key
            for key in self.irq_eventfds
            if key[0] == index
        ]
        for key in stale:
            fd = self.irq_eventfds.pop(key)
            self._close_fds([fd])

    def _handle_region_read(self, payload):
        if len(payload) < 16:
            raise OSError(errno.EINVAL, "short region read")
        off, region, count = struct.unpack_from("<QII", payload, 0)
        data = self._read_region(region, off, count)
        return struct.pack("<QII", off, region, len(data)) + data

    def _handle_region_write(self, payload):
        if len(payload) < 16:
            raise OSError(errno.EINVAL, "short region write")
        off, region, count = struct.unpack_from("<QII", payload, 0)
        data = payload[16 : 16 + count]
        if len(data) != count:
            raise OSError(errno.EINVAL, "short region write data")
        self._write_region(region, off, data)
        return struct.pack("<QII", off, region, count)

    def _read_region(self, region, off, count):
        if count > self.args.max_xfer:
            raise OSError(errno.EINVAL, "oversized read")
        if region in self.bars:
            data = self._read_bar_region(region, off, count)
            self._trace_access("read", region, off, data)
            return data
        if region == VFIO_PCI_CONFIG_REGION_INDEX:
            data = self._slice(self.config, off, count)
            self._trace_access("read", region, off, data)
            return data
        raise OSError(errno.EINVAL, "read from unimplemented region")

    def _write_region(self, region, off, data):
        if len(data) > self.args.max_xfer:
            raise OSError(errno.EINVAL, "oversized write")
        self._trace_access("write", region, off, data)
        if region in self.bars:
            self._write_bar_region(region, off, data)
        elif region == VFIO_PCI_CONFIG_REGION_INDEX:
            self._write_config(off, data)
        else:
            raise OSError(errno.EINVAL, "write to unimplemented region")

    def _trace_access(self, op, region, off, data):
        if not self.args.trace_access:
            return
        if region == VFIO_PCI_BAR0_REGION_INDEX and off >= FB_OFFSET and not self.args.trace_bar_all:
            return
        region_name = {
            VFIO_PCI_BAR0_REGION_INDEX: "bar0",
            1: "bar1",
            2: "bar2",
            3: "bar3",
            4: "bar4",
            5: "bar5",
            VFIO_PCI_CONFIG_REGION_INDEX: "cfg",
        }.get(region, f"region{region}")
        sample = data[: min(len(data), 16)]
        hex_bytes = " ".join(f"{b:02x}" for b in sample)
        if len(data) > len(sample):
            hex_bytes += " ..."
        line = f"[vfio-fakegpu] {op} {region_name}+0x{off:x} len={len(data)} {hex_bytes}"
        if line == self.trace_last:
            self.trace_repeat += 1
            return
        self._flush_trace_repeat()
        if self.trace_count >= self.args.trace_limit:
            return
        self.trace_last = line
        self.trace_repeat = 0
        self.trace_count += 1
        print(line, flush=True)

    def _flush_trace_repeat(self):
        if self.trace_last is not None and self.trace_repeat > 0:
            print(
                f"[vfio-fakegpu] previous access repeated {self.trace_repeat} more times",
                flush=True,
            )
            self.trace_repeat = 0

    def _slice(self, buf, off, count):
        end = off + count
        if off < 0 or end > len(buf):
            raise OSError(errno.EINVAL, "region access out of bounds")
        return bytes(buf[off:end])

    def _read_bar_region(self, region, off, count):
        data = bytearray(self._slice(self.bars[region], off, count))
        if region == VFIO_PCI_BAR0_REGION_INDEX and self.args.i915_ack_forcewake:
            for ack_off, value in self.i915_forcewake_ack.items():
                if off <= ack_off and ack_off + 4 <= off + count:
                    struct.pack_into("<I", data, ack_off - off, value)
        return bytes(data)

    def _write_config(self, off, data):
        end = off + len(data)
        if end > len(self.config):
            raise OSError(errno.EINVAL, "config write out of bounds")
        self.config[off:end] = data
        for bar_index in range(VFIO_PCI_BAR_REGION_COUNT):
            bar_off = 0x10 + bar_index * 4
            if off <= bar_off and bar_off + 4 <= end:
                self.config_bars[bar_index] = (
                    struct.unpack_from("<I", self.config, bar_off)[0] & ~0xF
                )
        self.config_bar0 = self.config_bars[VFIO_PCI_BAR0_REGION_INDEX]
        if off <= 0x10 and 0x14 <= end:
            put_u64(self.bar, REG_FB_BASE, self.config_bar0 + FB_OFFSET)

    def _reset_bars(self):
        self.i915_forcewake_ack = {}
        self.i915_reset_ctl = {}
        self.i915_aux_edid_offset = 0
        self.i915_aux_edid_segment = 0
        self.i915_ggtt = {}
        self.i915_planes = {}
        self.i915_ggtt_log_count = 0
        self.i915_plane_log_count = 0
        self.i915_dsb_log_count = 0
        self.i915_fb_write_weak_log_count = 0
        self.i915_dsb_exec_stack = set()
        self.i915_scanout_logged = False
        self.amdgpu_pending_scratch_test = False
        self.amdgpu_scratch_test_count = 0
        for state in self.amdgpu_sdma:
            state.update(
                {
                    "rb_cntl": 0,
                    "base_lo": 0,
                    "base_hi": 0,
                    "rptr_dw": 0,
                    "wptr_dw": 0,
                    "doorbell": 0,
                }
            )
        self.amdgpu_gfx.update(
            {
                "rb_cntl": 0,
                "base_lo": 0,
                "base_hi": 0,
                "rptr_dw": 0,
                "wptr_dw": 0,
                "rptr_addr_lo": 0,
                "rptr_addr_hi": 0,
                "doorbell": 0,
            }
        )
        self.amdgpu_srbm = {"me": 0, "pipe": 0, "queue": 0, "vmid": 0}
        # VMID for the currently-processing IB (set by INDIRECT_BUFFER); drives
        # the per-VM page-table walker fallback in _amdgpu_gpu_read.
        self.amdgpu_current_vmid = 0
        self.amdgpu_vm_miss_log = set()
        self.amdgpu_hqd = {}
        self.amdgpu_hqd_by_doorbell = {}
        self.amdgpu_doorbell_log = set()
        self.amdgpu_ih = {
            "cntl": 0,
            "base": 0,
            "rptr": 0,
            "wptr": 0,
            "wptr_addr_lo": 0,
            "wptr_addr_hi": 0,
        }
        for bar in self.bars.values():
            bar[:] = bytes(len(bar))
        self._init_bar()

    def _write_bar_region(self, region, off, data):
        bar = self.bars[region]
        end = off + len(data)
        if end > len(bar):
            raise OSError(errno.EINVAL, "BAR write out of bounds")
        bar[off:end] = data
        if self.args.amdgpu_polaris_shim:
            self._amdgpu_polaris_write(region, off, data)
        if region != VFIO_PCI_BAR0_REGION_INDEX:
            return
        if self.args.i915_ack_forcewake:
            self._i915_forcewake_write(off, data)
            self._i915_reset_write(off, data)
            self._i915_power_well_write(off, data)
            self._i915_dbuf_write(off, data)
            self._i915_pcu_write(off, data)
            self._i915_pll_lock_write(off, data)
        if self.args.i915_scanout_sniff:
            self._i915_scanout_write(off, data)
        if self.args.i915_virtual_edp:
            self._i915_aux_write(off, data)
        if off <= REG_FLUSH_CMD < end:
            self.flush_count += 1
            self.saw_flush = True
            x = get_u32(self.bar, REG_FLUSH_X)
            y = get_u32(self.bar, REG_FLUSH_Y)
            w = get_u32(self.bar, REG_FLUSH_W)
            h = get_u32(self.bar, REG_FLUSH_H)
            checksum, nonzero = sample_checksum(self.bar, FB_OFFSET, self.fb_size)
            self.last_checksum = checksum
            self.last_nonzero = nonzero
            if nonzero > 0:
                self.saw_pixels = True
            print(
                f"[vfio-fakegpu] flush#{self.flush_count} rect={x},{y} {w}x{h} "
                f"checksum=0x{checksum:08x} samples={nonzero}",
                flush=True,
            )
        elif not self.args.probe_no_fb and FB_OFFSET <= off < FB_OFFSET + self.fb_size:
            self.saw_pixels = True
        elif (
            self.args.amdgpu_count_low_vram_pixels
            and not self.saw_pixels
            and off < AMDGPU_GART_TABLE_VRAM
        ):
            self.saw_pixels = True
            checksum, nonzero = sample_checksum(
                self.bar, 0, min(self.fb_size, AMDGPU_GART_TABLE_VRAM)
            )
            self.last_checksum = checksum
            self.last_nonzero = nonzero

    def _amdgpu_polaris_write(self, region, off, data):
        end = off + len(data)
        if region == VFIO_PCI_BAR0_REGION_INDEX:
            self._amdgpu_gart_table_write(off, data)
        elif region == 5:
            if off <= AMDGPU_BAR5_SCRATCH_REG0 and AMDGPU_BAR5_SCRATCH_REG0 + 4 <= end:
                value = struct.unpack_from("<I", data, AMDGPU_BAR5_SCRATCH_REG0 - off)[0]
                self.amdgpu_pending_scratch_test = value == AMDGPU_RING_TEST_INITIAL
            if off <= AMDGPU_BAR5_CP_RB0_WPTR and AMDGPU_BAR5_CP_RB0_WPTR + 4 <= end:
                self._amdgpu_finish_scratch_test()
            self._amdgpu_sdma_mmio_write(off, data)
            self._amdgpu_gfx_mmio_write(off, data)
            self._amdgpu_hqd_mmio_write(off, data)
            self._amdgpu_ih_mmio_write(off, data)
            # SMU indirect-register hook: if the write hits a known IND_INDEX
            # port, pre-populate the corresponding IND_DATA so any subsequent
            # read returns a synthetic "SMU ready" value.
            for index_off, data_off in self._AMDGPU_SMC_IND_PAIRS:
                if off <= index_off and index_off + 4 <= end:
                    value = struct.unpack_from("<I", data, index_off - off)[0]
                    self._amdgpu_smu_handle_index_write(index_off, data_off, value)
            # SMU mailbox: when the kernel writes a new message to
            # mmSMC_MESSAGE_0, simulate the SMU completing it instantly by
            # re-arming mmSMC_RESP_0 to 1 ("OK"). Optionally route specific
            # message IDs to synthetic response handlers in the future.
            if off <= AMDGPU_BAR5_SMC_MESSAGE_0 and AMDGPU_BAR5_SMC_MESSAGE_0 + 4 <= end:
                msg = struct.unpack_from(
                    "<I", data, AMDGPU_BAR5_SMC_MESSAGE_0 - off
                )[0]
                self._amdgpu_smu_handle_message(msg)
        elif region == 2 and data:
            self._amdgpu_finish_scratch_test()
            self._amdgpu_sdma_doorbell_write(off, data)
            self._amdgpu_gfx_doorbell_write(off, data)
            self._amdgpu_hqd_doorbell_write(off, data)
            self._amdgpu_log_unclaimed_doorbell(off, data)

    def _amdgpu_gart_table_write(self, off, data):
        if not self.args.trace_access:
            return
        end = off + len(data)
        table_start = self.amdgpu_gart_table_off
        table_end = table_start + (AMDGPU_GART_SIZE // AMDGPU_GPU_PAGE_SIZE) * 8
        if end <= table_start or off >= table_end:
            return
        first = max(0, (max(off, table_start) - table_start) // 8)
        last = min(
            (AMDGPU_GART_SIZE // AMDGPU_GPU_PAGE_SIZE) - 1,
            (min(end, table_end) - table_start - 1) // 8,
        )
        for page_index in range(first, last + 1):
            pte_off = table_start + page_index * 8
            if not (off <= pte_off and pte_off + 8 <= end):
                continue
            if not (self.amdgpu_gart_pte_log_count < 24 or 0x700 <= page_index <= 0x780):
                continue
            pte = struct.unpack_from("<Q", data, pte_off - off)[0]
            print(
                f"[vfio-fakegpu] amdgpu gart-pte page=0x{page_index:x} "
                f"pte=0x{pte:016x}",
                flush=True,
            )
            self.amdgpu_gart_pte_log_count += 1

    def _amdgpu_finish_scratch_test(self):
        if not self.amdgpu_pending_scratch_test:
            return
        bar = self.bars.get(5)
        if bar is None or AMDGPU_BAR5_SCRATCH_REG0 + 4 > len(bar):
            return
        put_u32(bar, AMDGPU_BAR5_SCRATCH_REG0, AMDGPU_RING_TEST_DONE)
        self.amdgpu_pending_scratch_test = False
        self.amdgpu_scratch_test_count += 1
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu scratch ring-test complete "
                f"#{self.amdgpu_scratch_test_count}",
                flush=True,
            )

    def _amdgpu_sdma_mmio_write(self, off, data):
        end = off + len(data)
        for index, state in enumerate(self.amdgpu_sdma):
            base = index * AMDGPU_SDMA_STRIDE
            regs = {
                AMDGPU_SDMA_RB_CNTL + base: "rb_cntl",
                AMDGPU_SDMA_RB_BASE + base: "base_lo",
                AMDGPU_SDMA_RB_BASE_HI + base: "base_hi",
                AMDGPU_SDMA_RB_RPTR + base: "rptr_dw",
                AMDGPU_SDMA_RB_WPTR + base: "wptr_dw",
                AMDGPU_SDMA_DOORBELL + base: "doorbell",
            }
            for reg, name in regs.items():
                if off <= reg and reg + 4 <= end:
                    value = struct.unpack_from("<I", data, reg - off)[0]
                    if name in ("rptr_dw", "wptr_dw"):
                        value >>= 2
                    state[name] = value
                    if self.args.trace_access:
                        print(
                            f"[vfio-fakegpu] amdgpu sdma{index} {name}=0x{value:x}",
                            flush=True,
                        )
                    if name == "wptr_dw":
                        self._amdgpu_process_sdma_ring(index)

    def _amdgpu_sdma_doorbell_write(self, off, data):
        end = off + len(data)
        for index, state in enumerate(self.amdgpu_sdma):
            doorbell = state["doorbell"]
            if (doorbell & AMDGPU_SDMA_DOORBELL_ENABLE) == 0:
                continue
            doorbell_off = (doorbell & AMDGPU_SDMA_DOORBELL_OFFSET_MASK) * 4
            if off <= doorbell_off and doorbell_off + 4 <= end:
                value = struct.unpack_from("<I", data, doorbell_off - off)[0]
                state["wptr_dw"] = value >> 2
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] amdgpu sdma{index} doorbell "
                        f"off=0x{doorbell_off:x} wptr=0x{state['wptr_dw']:x}",
                        flush=True,
                    )
                self._amdgpu_process_sdma_ring(index)

    def _amdgpu_process_sdma_ring(self, index):
        state = self.amdgpu_sdma[index]
        ring_base = self._amdgpu_sdma_ring_base(state)
        ring_size_dw = self._amdgpu_sdma_ring_size_dw(state)
        if ring_base is None or ring_size_dw <= 0:
            if self.args.trace_access and state["wptr_dw"] != state["rptr_dw"]:
                print(
                    f"[vfio-fakegpu] amdgpu sdma{index} no-ring "
                    f"rb_cntl=0x{state['rb_cntl']:x} base_lo=0x{state['base_lo']:x} "
                    f"base_hi=0x{state['base_hi']:x} rptr=0x{state['rptr_dw']:x} "
                    f"wptr=0x{state['wptr_dw']:x}",
                    flush=True,
                )
            return
        rptr = state["rptr_dw"] % ring_size_dw
        wptr = state["wptr_dw"] % ring_size_dw
        pending = (wptr - rptr) % ring_size_dw
        if pending == 0:
            return

        processed = self._amdgpu_process_sdma_stream(
            index, ring_base, ring_size_dw, rptr, pending
        )
        if processed is None:
            return

        state["rptr_dw"] = state["wptr_dw"]
        rptr_reg = AMDGPU_SDMA_RB_RPTR + index * AMDGPU_SDMA_STRIDE
        bar = self.bars.get(5)
        if bar is not None and rptr_reg + 4 <= len(bar):
            put_u32(bar, rptr_reg, state["rptr_dw"] << 2)

    def _amdgpu_process_sdma_stream(
        self, index, ring_base, ring_size_dw, rptr, pending
    ):
        processed = 0
        while pending > 0 and processed < ring_size_dw:
            header = self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr)
            if header is None:
                return None
            op = header & 0xFF
            subop = (header >> 8) & 0xFF
            if op == AMDGPU_SDMA_OP_NOP:
                step = ((header >> 16) & 0x3FFF) + 1
            elif op == AMDGPU_SDMA_OP_COPY and subop == AMDGPU_SDMA_SUBOP_COPY_LINEAR:
                step = self._amdgpu_sdma_copy_linear(index, ring_base, ring_size_dw, rptr)
                if step is None:
                    return None
            elif op == AMDGPU_SDMA_OP_WRITE and subop == AMDGPU_SDMA_SUBOP_WRITE_LINEAR:
                step = self._amdgpu_sdma_write_linear(index, ring_base, ring_size_dw, rptr)
                if step is None:
                    return None
            elif op == AMDGPU_SDMA_OP_INDIRECT:
                step = self._amdgpu_sdma_indirect(index, ring_base, ring_size_dw, rptr)
                if step is None:
                    return None
            elif op == AMDGPU_SDMA_OP_FENCE:
                step = self._amdgpu_sdma_fence(index, ring_base, ring_size_dw, rptr)
                if step is None:
                    return None
            elif op == AMDGPU_SDMA_OP_TRAP:
                self._amdgpu_emit_sdma_trap_irq(index)
                step = 2
            elif op == AMDGPU_SDMA_OP_POLL_REGMEM:
                step = self._amdgpu_sdma_poll_regmem(
                    index, ring_base, ring_size_dw, rptr
                )
                if step is None:
                    return None
            elif op == AMDGPU_SDMA_OP_CONST_FILL:
                step = self._amdgpu_sdma_const_fill(index, ring_base, ring_size_dw, rptr)
                if step is None:
                    return None
            elif op == AMDGPU_SDMA_OP_GEN_PTEPDE:
                step = self._amdgpu_sdma_gen_ptepde(index, ring_base, ring_size_dw, rptr)
                if step is None:
                    return None
            elif op == AMDGPU_SDMA_OP_SRBM_WRITE:
                step = self._amdgpu_sdma_srbm_write(index, ring_base, ring_size_dw, rptr)
                if step is None:
                    return None
            else:
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] amdgpu sdma{index} unsupported packet "
                        f"op=0x{op:x} subop=0x{subop:x} header=0x{header:08x}",
                        flush=True,
                    )
                return None

            if step <= 0 or step > pending:
                return None
            rptr = (rptr + step) % ring_size_dw
            pending -= step
            processed += step

        if pending != 0:
            return None
        return processed

    def _amdgpu_sdma_ring_base(self, state):
        if (state["rb_cntl"] & AMDGPU_SDMA_RB_ENABLE) == 0:
            return None
        return (state["base_lo"] << 8) | (state["base_hi"] << 40)

    def _amdgpu_sdma_ring_size_dw(self, state):
        size_order = (
            state["rb_cntl"] & AMDGPU_SDMA_RB_SIZE_MASK
        ) >> AMDGPU_SDMA_RB_SIZE_SHIFT
        if size_order <= 0 or size_order > 24:
            return 0
        return 1 << size_order

    def _amdgpu_sdma_read_dw(self, ring_base, ring_size_dw, rptr_dw):
        ring_off = (rptr_dw % ring_size_dw) * 4
        data = self._amdgpu_gpu_read(ring_base + ring_off, 4)
        if data is None:
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu sdma ring-read miss "
                    f"addr=0x{ring_base + ring_off:x}",
                    flush=True,
                )
            return None
        return struct.unpack_from("<I", data, 0)[0]

    def _amdgpu_sdma_copy_linear(self, index, ring_base, ring_size_dw, rptr_dw):
        fields = [
            self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + i)
            for i in range(7)
        ]
        if any(value is None for value in fields):
            return None
        _header, count_dw, _parameter, src_lo, src_hi, dst_lo, dst_hi = fields
        count = count_dw & AMDGPU_SDMA_COPY_COUNT_MASK
        if count == 0 or count > 0x400000:
            return None
        src = src_lo | (src_hi << 32)
        dst = dst_lo | (dst_hi << 32)
        data = self._amdgpu_gpu_read(src, count)
        if data is None or not self._amdgpu_gpu_write(dst, data):
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu sdma{index} copy-linear miss "
                    f"src=0x{src:x} dst=0x{dst:x} count={count}",
                    flush=True,
                )
            return None
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu sdma{index} copy-linear "
                f"src=0x{src:x} dst=0x{dst:x} count={count}",
                flush=True,
            )
        return 7

    def _amdgpu_sdma_write_linear(self, index, ring_base, ring_size_dw, rptr_dw):
        fields = [
            self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + i)
            for i in range(5)
        ]
        if any(value is None for value in fields):
            return None
        _header, dst_lo, dst_hi, count_dw, first_data = fields
        count = count_dw & AMDGPU_SDMA_WRITE_COUNT_MASK
        if count == 0 or count > 1024:
            return None
        dst = dst_lo | (dst_hi << 32)
        values = [first_data]
        for i in range(1, count):
            value = self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + 4 + i)
            if value is None:
                return None
            values.append(value)
        data = b"".join(struct.pack("<I", value) for value in values)
        if not self._amdgpu_gpu_write(dst, data):
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu sdma{index} linear-write miss "
                    f"dst=0x{dst:x} count={count}",
                    flush=True,
                )
            return None
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu sdma{index} linear-write "
                f"dst=0x{dst:x} count={count}",
                flush=True,
            )
        return 4 + count

    def _amdgpu_sdma_indirect(self, index, ring_base, ring_size_dw, rptr_dw):
        fields = [
            self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + i)
            for i in range(6)
        ]
        if any(value is None for value in fields):
            return None
        header, base_lo, base_hi, size_dw, _csa_lo, _csa_hi = fields
        ib_addr = (base_lo & 0xFFFFFFE0) | (base_hi << 32)
        length_dw = size_dw & AMDGPU_SDMA_INDIRECT_SIZE_MASK
        # sdma_v3 SDMA_OP_INDIRECT packet encodes VMID at bits [19:16] of the
        # header. The IB body executes in that VM context, so we need to set
        # amdgpu_current_vmid before reading IB packets through the VM walker.
        vmid = (header >> 16) & 0xF
        if length_dw == 0 or length_dw > 4096:
            return None
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu sdma{index} indirect "
                f"addr=0x{ib_addr:x} length={length_dw} vmid={vmid}",
                flush=True,
            )
        prev_vmid = self.amdgpu_current_vmid
        self.amdgpu_current_vmid = vmid
        try:
            result = self._amdgpu_process_sdma_stream(
                index, ib_addr, length_dw, 0, length_dw
            )
        finally:
            self.amdgpu_current_vmid = prev_vmid
        if result is None:
            return None
        return 6

    def _amdgpu_sdma_fence(self, index, ring_base, ring_size_dw, rptr_dw):
        fields = [
            self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + i)
            for i in range(4)
        ]
        if any(value is None for value in fields):
            return None
        _header, addr_lo, addr_hi, value = fields
        addr = addr_lo | (addr_hi << 32)
        if not self._amdgpu_gpu_write(addr, struct.pack("<I", value)):
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu sdma{index} fence miss "
                    f"addr=0x{addr:x} value=0x{value:08x}",
                    flush=True,
                )
            return None
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu sdma{index} fence "
                f"addr=0x{addr:x} value=0x{value:08x}",
                flush=True,
            )
        return 4

    def _amdgpu_sdma_poll_regmem(self, index, ring_base, ring_size_dw, rptr_dw):
        fields = [
            self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + i)
            for i in range(6)
        ]
        if any(value is None for value in fields):
            return None
        header, addr_lo, addr_hi, value, mask, _control = fields
        mem_poll = (header >> 31) & 1
        func = (header >> 28) & 0x7
        if self.args.trace_access:
            detail = ""
            if mem_poll:
                addr = addr_lo | (addr_hi << 32)
                data = self._amdgpu_gpu_read(addr, 4)
                observed = None if data is None else struct.unpack_from("<I", data, 0)[0]
                if observed is None:
                    detail = f" addr=0x{addr:x} observed=miss"
                else:
                    detail = f" addr=0x{addr:x} observed=0x{observed:08x}"
            print(
                f"[vfio-fakegpu] amdgpu sdma{index} poll-regmem "
                f"func={func} value=0x{value:08x} mask=0x{mask:08x}{detail}",
                flush=True,
            )
        return 6

    def _amdgpu_sdma_const_fill(self, index, ring_base, ring_size_dw, rptr_dw):
        fields = [
            self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + i)
            for i in range(5)
        ]
        if any(value is None for value in fields):
            return None
        _header, dst_lo, dst_hi, data32, count_dw = fields
        count = count_dw & AMDGPU_SDMA_CONST_FILL_COUNT_MASK
        if count == 0 or count > 0x400000:
            return None
        dst = dst_lo | (dst_hi << 32)
        data = (struct.pack("<I", data32) * ((count + 3) // 4))[:count]
        if not self._amdgpu_gpu_write(dst, data):
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu sdma{index} const-fill miss "
                    f"dst=0x{dst:x} data=0x{data32:08x} count={count}",
                    flush=True,
                )
            return None
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu sdma{index} const-fill "
                f"dst=0x{dst:x} data=0x{data32:08x} count={count}",
                flush=True,
            )
        return 5

    def _amdgpu_sdma_gen_ptepde(self, index, ring_base, ring_size_dw, rptr_dw):
        fields = [
            self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + i)
            for i in range(10)
        ]
        if any(value is None for value in fields):
            return None
        (
            _header,
            dst_lo,
            dst_hi,
            flags_lo,
            flags_hi,
            value_lo,
            value_hi,
            incr,
            _reserved,
            count,
        ) = fields
        if count == 0 or count > 65536:
            return None
        dst = dst_lo | (dst_hi << 32)
        flags = flags_lo | (flags_hi << 32)
        value = value_lo | (value_hi << 32)
        data = bytearray(count * 8)
        for i in range(count):
            struct.pack_into("<Q", data, i * 8, ((value + i * incr) | flags) & 0xFFFFFFFFFFFFFFFF)
        if not self._amdgpu_gpu_write(dst, data):
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu sdma{index} gen-ptepde miss "
                    f"dst=0x{dst:x} value=0x{value:x} flags=0x{flags:x} count={count}",
                    flush=True,
                )
            return None
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu sdma{index} gen-ptepde "
                f"dst=0x{dst:x} value=0x{value:x} flags=0x{flags:x} "
                f"incr=0x{incr:x} count={count}",
                flush=True,
            )
        return 10

    def _amdgpu_sdma_srbm_write(self, index, ring_base, ring_size_dw, rptr_dw):
        fields = [
            self._amdgpu_sdma_read_dw(ring_base, ring_size_dw, rptr_dw + i)
            for i in range(3)
        ]
        if any(value is None for value in fields):
            return None
        _header, reg, value = fields
        bar = self.bars.get(5)
        reg_off = reg * 4
        if bar is not None and 0 <= reg_off and reg_off + 4 <= len(bar):
            put_u32(bar, reg_off, value)
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu sdma{index} srbm-write "
                f"reg=0x{reg:x} value=0x{value:08x}",
                flush=True,
            )
        return 3

    def _amdgpu_hqd_mmio_write(self, off, data):
        end = off + len(data)
        if off <= AMDGPU_BAR5_SRBM_GFX_CNTL and AMDGPU_BAR5_SRBM_GFX_CNTL + 4 <= end:
            value = struct.unpack_from("<I", data, AMDGPU_BAR5_SRBM_GFX_CNTL - off)[0]
            self.amdgpu_srbm = {
                "pipe": value & 0x3,
                "me": (value >> 2) & 0x3,
                "vmid": (value >> 4) & 0xF,
                "queue": (value >> 8) & 0x7,
            }
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu srbm me={self.amdgpu_srbm['me']} "
                    f"pipe={self.amdgpu_srbm['pipe']} queue={self.amdgpu_srbm['queue']} "
                    f"vmid={self.amdgpu_srbm['vmid']}",
                    flush=True,
                )

        regs = {
            AMDGPU_BAR5_CP_HQD_ACTIVE: "active",
            AMDGPU_BAR5_CP_HQD_PQ_BASE: "base_lo",
            AMDGPU_BAR5_CP_HQD_PQ_BASE_HI: "base_hi",
            AMDGPU_BAR5_CP_HQD_PQ_RPTR: "rptr_dw",
            AMDGPU_BAR5_CP_HQD_PQ_RPTR_REPORT_ADDR: "rptr_addr_lo",
            AMDGPU_BAR5_CP_HQD_PQ_RPTR_REPORT_ADDR_HI: "rptr_addr_hi",
            AMDGPU_BAR5_CP_HQD_PQ_WPTR_POLL_ADDR: "wptr_addr_lo",
            AMDGPU_BAR5_CP_HQD_PQ_WPTR_POLL_ADDR_HI: "wptr_addr_hi",
            AMDGPU_BAR5_CP_HQD_PQ_DOORBELL_CONTROL: "doorbell",
            AMDGPU_BAR5_CP_HQD_PQ_WPTR: "wptr_dw",
            AMDGPU_BAR5_CP_HQD_PQ_CONTROL: "pq_control",
        }
        state = None
        for reg, name in regs.items():
            if off <= reg and reg + 4 <= end:
                if state is None:
                    state = self._amdgpu_get_hqd_state()
                value = struct.unpack_from("<I", data, reg - off)[0]
                state[name] = value
                if name == "doorbell":
                    self._amdgpu_register_hqd_doorbell(state)
                if self.args.trace_access and name in (
                    "base_lo",
                    "base_hi",
                    "rptr_addr_lo",
                    "rptr_addr_hi",
                    "doorbell",
                    "wptr_dw",
                    "pq_control",
                    "active",
                ):
                    print(
                        f"[vfio-fakegpu] amdgpu {state['label']} {name}=0x{value:x}",
                        flush=True,
                    )
                if name == "wptr_dw":
                    self._amdgpu_process_hqd_ring(state)

        if (
            off <= AMDGPU_BAR5_CP_HQD_DEQUEUE_REQUEST
            and AMDGPU_BAR5_CP_HQD_DEQUEUE_REQUEST + 4 <= end
        ):
            state = self._amdgpu_get_hqd_state()
            state["active"] = 0
            bar = self.bars.get(5)
            if bar is not None:
                put_u32(bar, AMDGPU_BAR5_CP_HQD_ACTIVE, 0)
            if self.args.trace_access:
                value = struct.unpack_from(
                    "<I", data, AMDGPU_BAR5_CP_HQD_DEQUEUE_REQUEST - off
                )[0]
                print(
                    f"[vfio-fakegpu] amdgpu {state['label']} dequeue=0x{value:x}",
                    flush=True,
                )

    def _amdgpu_hqd_doorbell_write(self, off, data):
        end = off + len(data)
        handled = False
        for doorbell_off, state in list(self.amdgpu_hqd_by_doorbell.items()):
            if off <= doorbell_off and doorbell_off + 4 <= end:
                value = struct.unpack_from("<I", data, doorbell_off - off)[0]
                state["wptr_dw"] = value
                handled = True
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] amdgpu {state['label']} doorbell "
                        f"off=0x{doorbell_off:x} wptr=0x{value:x}",
                        flush=True,
                    )
                self._amdgpu_process_hqd_ring(state)
        return handled

    def _amdgpu_log_unclaimed_doorbell(self, off, data):
        if not self.args.trace_access:
            return
        end = off + len(data)
        for doorbell_off in range(off - (off % 4), end, 4):
            if not (off <= doorbell_off and doorbell_off + 4 <= end):
                continue
            if doorbell_off in self.amdgpu_hqd_by_doorbell:
                continue
            if doorbell_off == (self.amdgpu_gfx.get("doorbell", 0) & AMDGPU_GFX_DOORBELL_OFFSET_MASK):
                continue
            if any(
                (state["doorbell"] & AMDGPU_SDMA_DOORBELL_ENABLE)
                and doorbell_off == (state["doorbell"] & AMDGPU_SDMA_DOORBELL_OFFSET_MASK) * 4
                for state in self.amdgpu_sdma
            ):
                continue
            if doorbell_off in self.amdgpu_doorbell_log:
                continue
            self.amdgpu_doorbell_log.add(doorbell_off)
            value = struct.unpack_from("<I", data, doorbell_off - off)[0]
            print(
                f"[vfio-fakegpu] amdgpu unclaimed doorbell "
                f"off=0x{doorbell_off:x} value=0x{value:x}",
                flush=True,
            )

    def _amdgpu_get_hqd_state(self, key=None, label=None):
        if key is None:
            key = (
                self.amdgpu_srbm["me"],
                self.amdgpu_srbm["pipe"],
                self.amdgpu_srbm["queue"],
            )
        state = self.amdgpu_hqd.get(key)
        if state is None:
            state = {
                "key": key,
                "label": label or self._amdgpu_hqd_label(key),
                "active": 0,
                "base_lo": 0,
                "base_hi": 0,
                "rptr_dw": 0,
                "wptr_dw": 0,
                "rptr_addr_lo": 0,
                "rptr_addr_hi": 0,
                "wptr_addr_lo": 0,
                "wptr_addr_hi": 0,
                "doorbell": 0,
                "pq_control": 0,
            }
            self.amdgpu_hqd[key] = state
        elif label is not None:
            state["label"] = label
        return state

    def _amdgpu_hqd_label(self, key):
        if isinstance(key, tuple) and len(key) == 2 and key[0] == "doorbell":
            index = key[1]
            if index == AMDGPU_DOORBELL_KIQ:
                return "kiq"
            if (
                AMDGPU_DOORBELL_MEC_RING0
                <= index
                < AMDGPU_DOORBELL_MEC_RING0 + AMDGPU_DOORBELL_MEC_RING_COUNT
            ):
                return f"comp{index - AMDGPU_DOORBELL_MEC_RING0}"
        if isinstance(key, tuple) and len(key) == 3:
            return f"hqd{key[0]}.{key[1]}.{key[2]}"
        return "hqd"

    def _amdgpu_register_hqd_doorbell(self, state):
        if (state["doorbell"] & AMDGPU_HQD_DOORBELL_ENABLE) == 0:
            return
        doorbell_off = state["doorbell"] & AMDGPU_HQD_DOORBELL_OFFSET_MASK
        self.amdgpu_hqd_by_doorbell[doorbell_off] = state
        doorbell_index = doorbell_off // 4
        if doorbell_index == AMDGPU_DOORBELL_KIQ:
            state["label"] = "kiq"
        elif (
            AMDGPU_DOORBELL_MEC_RING0
            <= doorbell_index
            < AMDGPU_DOORBELL_MEC_RING0 + AMDGPU_DOORBELL_MEC_RING_COUNT
        ):
            state["label"] = f"comp{doorbell_index - AMDGPU_DOORBELL_MEC_RING0}"

    def _amdgpu_process_hqd_ring(self, state):
        ring_base = self._amdgpu_hqd_ring_base(state)
        ring_size_dw = self._amdgpu_hqd_ring_size_dw(state)
        if ring_base is None or ring_size_dw <= 0:
            if self.args.trace_access and state["wptr_dw"] != state["rptr_dw"]:
                print(
                    f"[vfio-fakegpu] amdgpu {state['label']} no-ring "
                    f"pq_control=0x{state['pq_control']:x} base_lo=0x{state['base_lo']:x} "
                    f"base_hi=0x{state['base_hi']:x} rptr=0x{state['rptr_dw']:x} "
                    f"wptr=0x{state['wptr_dw']:x}",
                    flush=True,
                )
            return
        rptr = state["rptr_dw"] % ring_size_dw
        wptr = state["wptr_dw"] % ring_size_dw
        pending = (wptr - rptr) % ring_size_dw
        if pending == 0:
            return
        processed = self._amdgpu_process_gfx_stream(
            ring_base, ring_size_dw, rptr, pending, state["label"]
        )
        if processed is None:
            return
        state["rptr_dw"] = state["wptr_dw"]
        self._amdgpu_hqd_write_rptr(state)

    def _amdgpu_hqd_ring_base(self, state):
        if state["base_lo"] == 0 and state["base_hi"] == 0:
            return None
        return (state["base_lo"] | (state["base_hi"] << 32)) << 8

    def _amdgpu_hqd_ring_size_dw(self, state):
        size_order = state["pq_control"] & AMDGPU_HQD_PQ_QUEUE_SIZE_MASK
        if size_order <= 0 or size_order > 24:
            return 0
        return 1 << (size_order + 1)

    def _amdgpu_hqd_write_rptr(self, state):
        addr_lo = state["rptr_addr_lo"] & 0xFFFFFFFC
        addr_hi = state["rptr_addr_hi"] & 0xFFFF
        if addr_lo != 0 or addr_hi != 0:
            self._amdgpu_gpu_write(
                addr_lo | (addr_hi << 32), struct.pack("<I", state["rptr_dw"])
            )

    def _amdgpu_hqd_from_mqd(self, doorbell_index, mqd_addr, wptr_addr):
        data = self._amdgpu_gpu_read(mqd_addr, AMDGPU_VI_MQD_READ_SIZE)
        if data is None or len(data) < AMDGPU_VI_MQD_READ_SIZE:
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu map-queue mqd-read miss "
                    f"doorbell=0x{doorbell_index:x} mqd=0x{mqd_addr:x}",
                    flush=True,
                )
            return None
        state = self._amdgpu_get_hqd_state(("doorbell", doorbell_index))
        state.update(
            {
                "base_lo": struct.unpack_from("<I", data, AMDGPU_VI_MQD_PQ_BASE_LO * 4)[0],
                "base_hi": struct.unpack_from("<I", data, AMDGPU_VI_MQD_PQ_BASE_HI * 4)[0],
                "rptr_dw": struct.unpack_from("<I", data, AMDGPU_VI_MQD_PQ_RPTR * 4)[0],
                "rptr_addr_lo": struct.unpack_from(
                    "<I", data, AMDGPU_VI_MQD_PQ_RPTR_REPORT_ADDR_LO * 4
                )[0],
                "rptr_addr_hi": struct.unpack_from(
                    "<I", data, AMDGPU_VI_MQD_PQ_RPTR_REPORT_ADDR_HI * 4
                )[0],
                "wptr_addr_lo": struct.unpack_from(
                    "<I", data, AMDGPU_VI_MQD_PQ_WPTR_POLL_ADDR_LO * 4
                )[0],
                "wptr_addr_hi": struct.unpack_from(
                    "<I", data, AMDGPU_VI_MQD_PQ_WPTR_POLL_ADDR_HI * 4
                )[0],
                "doorbell": struct.unpack_from(
                    "<I", data, AMDGPU_VI_MQD_PQ_DOORBELL_CONTROL * 4
                )[0],
                "wptr_dw": struct.unpack_from("<I", data, AMDGPU_VI_MQD_PQ_WPTR * 4)[0],
                "pq_control": struct.unpack_from(
                    "<I", data, AMDGPU_VI_MQD_PQ_CONTROL * 4
                )[0],
                "active": 1,
            }
        )
        if state["doorbell"] == 0:
            state["doorbell"] = (doorbell_index << 2) | AMDGPU_HQD_DOORBELL_ENABLE
        if wptr_addr:
            state["wptr_addr_lo"] = wptr_addr & 0xFFFFFFFC
            state["wptr_addr_hi"] = (wptr_addr >> 32) & 0xFFFF
        self._amdgpu_register_hqd_doorbell(state)
        if self.args.trace_access:
            ring_base = self._amdgpu_hqd_ring_base(state) or 0
            print(
                f"[vfio-fakegpu] amdgpu map-queue {state['label']} "
                f"doorbell=0x{doorbell_index:x} ring=0x{ring_base:x} "
                f"size_dw={self._amdgpu_hqd_ring_size_dw(state)} "
                f"rptr_addr=0x{state['rptr_addr_lo'] | (state['rptr_addr_hi'] << 32):x}",
                flush=True,
            )
        return state

    def _amdgpu_ih_mmio_write(self, off, data):
        end = off + len(data)
        regs = {
            AMDGPU_BAR5_IH_RB_CNTL: "cntl",
            AMDGPU_BAR5_IH_RB_BASE: "base",
            AMDGPU_BAR5_IH_RB_RPTR: "rptr",
            AMDGPU_BAR5_IH_RB_WPTR: "wptr",
            AMDGPU_BAR5_IH_RB_WPTR_ADDR_LO: "wptr_addr_lo",
            AMDGPU_BAR5_IH_RB_WPTR_ADDR_HI: "wptr_addr_hi",
        }
        for reg, name in regs.items():
            if off <= reg and reg + 4 <= end:
                value = struct.unpack_from("<I", data, reg - off)[0]
                if name in ("rptr", "wptr"):
                    value &= AMDGPU_IH_WPTR_MASK
                self.amdgpu_ih[name] = value
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] amdgpu ih {name}=0x{value:x}",
                        flush=True,
                    )

    def _amdgpu_ih_ring_base(self):
        if self.amdgpu_ih["base"] == 0:
            return None
        return self.amdgpu_ih["base"] << 8

    def _amdgpu_ih_ring_size(self):
        size_order = (
            self.amdgpu_ih["cntl"] & AMDGPU_IH_RB_SIZE_MASK
        ) >> AMDGPU_IH_RB_SIZE_SHIFT
        if size_order <= 0 or size_order > 24:
            return 0
        return 4 << size_order

    def _amdgpu_emit_eop_irq(self, label):
        ring_id = self._amdgpu_eop_ring_id(label)
        if ring_id is None:
            return
        self._amdgpu_emit_ih_vector(AMDGPU_IV_SRCID_CP_END_OF_PIPE, ring_id)

    def _amdgpu_emit_sdma_trap_irq(self, index):
        self._amdgpu_emit_ih_vector(AMDGPU_IV_SRCID_SDMA_TRAP, index & 0x3)

    def _amdgpu_eop_ring_id(self, label):
        if label == "gfx":
            return 0
        if label.startswith("comp"):
            try:
                index = int(label[4:])
            except ValueError:
                return None
            pipe = index % 4
            queue = index // 4
            me = 1
            return (queue << 4) | (me << 2) | pipe
        return None

    def _amdgpu_emit_ih_vector(self, src_id, ring_id, src_data=0):
        if (self.amdgpu_ih["cntl"] & AMDGPU_IH_RB_ENABLE) == 0:
            return
        ring_base = self._amdgpu_ih_ring_base()
        ring_size = self._amdgpu_ih_ring_size()
        if ring_base is None or ring_size < 16:
            return
        wptr = self.amdgpu_ih["wptr"] % ring_size
        vector = struct.pack("<IIII", src_id & 0xFF, src_data & 0x0FFFFFFF, ring_id & 0xFF, 0)
        if not self._dma_write(ring_base + wptr, vector):
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu ih vector-write miss "
                    f"dma=0x{ring_base + wptr:x} src=0x{src_id:x}",
                    flush=True,
                )
            return
        wptr = (wptr + 16) % ring_size
        self.amdgpu_ih["wptr"] = wptr
        bar = self.bars.get(5)
        if bar is not None and AMDGPU_BAR5_IH_RB_WPTR + 4 <= len(bar):
            put_u32(bar, AMDGPU_BAR5_IH_RB_WPTR, wptr)
        wptr_addr = (
            (self.amdgpu_ih["wptr_addr_lo"] & 0xFFFFFFFC)
            | ((self.amdgpu_ih["wptr_addr_hi"] & 0xFF) << 32)
        )
        if wptr_addr:
            if not self._dma_write(wptr_addr, struct.pack("<I", wptr)):
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] amdgpu ih wptr-write miss "
                        f"dma=0x{wptr_addr:x} value=0x{wptr:x}",
                        flush=True,
                    )
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu ih vector src=0x{src_id:x} "
                f"ring_id=0x{ring_id:x} wptr=0x{wptr:x}",
                flush=True,
            )
        # Prefer MSI-X (single vector 0 — Linux's tonga_ih registers one
        # handler regardless of vector count); fall back to legacy MSI if
        # MSI-X isn't bound yet.
        if (VFIO_PCI_MSIX_IRQ_INDEX, 0) in self.irq_eventfds:
            self._trigger_irq(VFIO_PCI_MSIX_IRQ_INDEX, 0)
        else:
            self._trigger_irq(VFIO_PCI_MSI_IRQ_INDEX, 0)

    def _trigger_irq(self, index, subindex):
        fd = self.irq_eventfds.get((index, subindex))
        if fd is None:
            return
        try:
            os.write(fd, struct.pack("<Q", 1))
        except OSError as ex:
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] irq-trigger failed index={index} "
                    f"subindex={subindex} errno={ex.errno}",
                    flush=True,
                )
            return
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] irq-trigger index={index} subindex={subindex}",
                flush=True,
            )

    def _amdgpu_gfx_mmio_write(self, off, data):
        end = off + len(data)
        regs = {
            AMDGPU_BAR5_CP_RB0_CNTL: "rb_cntl",
            AMDGPU_BAR5_CP_RB0_BASE: "base_lo",
            AMDGPU_BAR5_CP_RB0_BASE_HI: "base_hi",
            AMDGPU_BAR5_CP_RB0_RPTR_ADDR: "rptr_addr_lo",
            AMDGPU_BAR5_CP_RB0_RPTR_ADDR_HI: "rptr_addr_hi",
            AMDGPU_BAR5_CP_RB0_WPTR: "wptr_dw",
            AMDGPU_BAR5_CP_RB_DOORBELL_CONTROL: "doorbell",
        }
        for reg, name in regs.items():
            if off <= reg and reg + 4 <= end:
                value = struct.unpack_from("<I", data, reg - off)[0]
                self.amdgpu_gfx[name] = value
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] amdgpu gfx {name}=0x{value:x}",
                        flush=True,
                    )
                if name == "wptr_dw":
                    self._amdgpu_process_gfx_ring()

    def _amdgpu_gfx_doorbell_write(self, off, data):
        doorbell = self.amdgpu_gfx["doorbell"]
        if (doorbell & AMDGPU_GFX_DOORBELL_ENABLE) == 0:
            return
        doorbell_off = doorbell & AMDGPU_GFX_DOORBELL_OFFSET_MASK
        end = off + len(data)
        if off <= doorbell_off and doorbell_off + 4 <= end:
            value = struct.unpack_from("<I", data, doorbell_off - off)[0]
            self.amdgpu_gfx["wptr_dw"] = value
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu gfx doorbell "
                    f"off=0x{doorbell_off:x} wptr=0x{value:x}",
                    flush=True,
                )
            self._amdgpu_process_gfx_ring()

    def _amdgpu_process_gfx_ring(self):
        state = self.amdgpu_gfx
        ring_base = self._amdgpu_gfx_ring_base(state)
        ring_size_dw = self._amdgpu_gfx_ring_size_dw(state)
        if ring_base is None or ring_size_dw <= 0:
            if self.args.trace_access and state["wptr_dw"] != state["rptr_dw"]:
                print(
                    f"[vfio-fakegpu] amdgpu gfx no-ring "
                    f"rb_cntl=0x{state['rb_cntl']:x} base_lo=0x{state['base_lo']:x} "
                    f"base_hi=0x{state['base_hi']:x} rptr=0x{state['rptr_dw']:x} "
                    f"wptr=0x{state['wptr_dw']:x}",
                    flush=True,
                )
            return
        rptr = state["rptr_dw"] % ring_size_dw
        wptr = state["wptr_dw"] % ring_size_dw
        pending = (wptr - rptr) % ring_size_dw
        if pending == 0:
            return
        processed = self._amdgpu_process_gfx_stream(
            ring_base, ring_size_dw, rptr, pending, "gfx"
        )
        if processed is None:
            return
        state["rptr_dw"] = state["wptr_dw"]
        self._amdgpu_gfx_write_rptr(state["rptr_dw"])

    def _amdgpu_process_gfx_stream(self, ring_base, ring_size_dw, rptr, pending, label="gfx"):
        processed = 0
        while pending > 0 and processed < ring_size_dw:
            header = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr, label)
            if header is None:
                return None
            packet_type = (header >> 30) & 0x3
            if packet_type == AMDGPU_GFX_PACKET2:
                step = 1
            elif packet_type == AMDGPU_GFX_PACKET3:
                op = (header >> 8) & 0xFF
                count = (header >> 16) & 0x3FFF
                if op == AMDGPU_GFX_PACKET3_NOP:
                    step = 1
                else:
                    step = count + 2
                if step > pending:
                    return None
                if not self._amdgpu_gfx_execute_packet3(
                    op, count, ring_base, ring_size_dw, rptr, label
                ):
                    return None
            else:
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] amdgpu {label} unsupported packet "
                        f"type={packet_type} header=0x{header:08x}",
                        flush=True,
                    )
                return None
            rptr = (rptr + step) % ring_size_dw
            pending -= step
            processed += step
        if pending != 0:
            return None
        return processed

    def _amdgpu_gfx_execute_packet3(self, op, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if op in (
            AMDGPU_GFX_PACKET3_NOP,
            AMDGPU_GFX_PACKET3_SET_BASE,
            AMDGPU_GFX_PACKET3_CLEAR_STATE,
            AMDGPU_GFX_PACKET3_COND_EXEC,
            AMDGPU_GFX_PACKET3_CONTEXT_CONTROL,
            AMDGPU_GFX_PACKET3_PFP_SYNC_ME,
            AMDGPU_GFX_PACKET3_SURFACE_SYNC,
            AMDGPU_GFX_PACKET3_EVENT_WRITE,
            AMDGPU_GFX_PACKET3_PREAMBLE_CNTL,
            AMDGPU_GFX_PACKET3_ACQUIRE_MEM,
            AMDGPU_GFX_PACKET3_SWITCH_BUFFER,
            AMDGPU_GFX_PACKET3_SET_RESOURCES,
            AMDGPU_GFX_PACKET3_UNMAP_QUEUES,
            AMDGPU_GFX_PACKET3_QUERY_STATUS,
        ):
            return True
        if op in (
            AMDGPU_GFX_PACKET3_SET_CONFIG_REG,
            AMDGPU_GFX_PACKET3_SET_CONTEXT_REG,
            AMDGPU_GFX_PACKET3_SET_SH_REG,
            AMDGPU_GFX_PACKET3_SET_UCONFIG_REG,
        ):
            return self._amdgpu_gfx_set_reg(op, count, ring_base, ring_size_dw, rptr, label)
        if op == AMDGPU_GFX_PACKET3_WRITE_DATA:
            return self._amdgpu_gfx_write_data(count, ring_base, ring_size_dw, rptr, label)
        if op == AMDGPU_GFX_PACKET3_WAIT_REG_MEM:
            return self._amdgpu_gfx_wait_reg_mem(count, ring_base, ring_size_dw, rptr, label)
        if op == AMDGPU_GFX_PACKET3_COPY_DATA:
            return self._amdgpu_gfx_copy_data(count, ring_base, ring_size_dw, rptr, label)
        if op in (
            AMDGPU_GFX_PACKET3_INDIRECT_BUFFER,
            AMDGPU_GFX_PACKET3_INDIRECT_BUFFER_CONST,
        ):
            return self._amdgpu_gfx_indirect_buffer(count, ring_base, ring_size_dw, rptr, label)
        if op == AMDGPU_GFX_PACKET3_EVENT_WRITE_EOP:
            return self._amdgpu_gfx_event_write_eop(count, ring_base, ring_size_dw, rptr, label)
        if op == AMDGPU_GFX_PACKET3_RELEASE_MEM:
            return self._amdgpu_gfx_release_mem(count, ring_base, ring_size_dw, rptr, label)
        if op == AMDGPU_GFX_PACKET3_MAP_QUEUES:
            return self._amdgpu_gfx_map_queues(count, ring_base, ring_size_dw, rptr, label)
        if op == AMDGPU_GFX_PACKET3_DISPATCH_DIRECT:
            return self._amdgpu_gfx_dispatch_direct(count, ring_base, ring_size_dw, rptr, label)
        if op == AMDGPU_GFX_PACKET3_DISPATCH_INDIRECT:
            return self._amdgpu_gfx_dispatch_indirect(count, ring_base, ring_size_dw, rptr, label)
        if self.args.trace_access:
            header = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr, label)
            print(
                f"[vfio-fakegpu] amdgpu {label} skip packet3 "
                f"op=0x{op:x} count={count} header=0x{header:08x}",
                flush=True,
            )
        return True

    def _amdgpu_gfx_ring_base(self, state):
        if state["base_lo"] == 0 and state["base_hi"] == 0:
            return None
        rb_addr = state["base_lo"] | (state["base_hi"] << 32)
        return rb_addr << 8

    def _amdgpu_gfx_ring_size_dw(self, state):
        size_order = state["rb_cntl"] & AMDGPU_GFX_RB_SIZE_MASK
        if size_order <= 0 or size_order > 24:
            return 0
        return 1 << (size_order + 1)

    def _amdgpu_gfx_read_dw(self, ring_base, ring_size_dw, rptr_dw, label="gfx"):
        ring_off = (rptr_dw % ring_size_dw) * 4
        data = self._amdgpu_gpu_read(ring_base + ring_off, 4)
        if data is None:
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu {label} ring-read miss "
                    f"addr=0x{ring_base + ring_off:x}",
                    flush=True,
                )
            return None
        return struct.unpack_from("<I", data, 0)[0]

    def _amdgpu_gfx_write_rptr(self, rptr_dw):
        bar = self.bars.get(5)
        if bar is not None and AMDGPU_BAR5_CP_RB0_RPTR + 4 <= len(bar):
            put_u32(bar, AMDGPU_BAR5_CP_RB0_RPTR, rptr_dw)
        addr_lo = self.amdgpu_gfx["rptr_addr_lo"] & 0xFFFFFFFC
        addr_hi = self.amdgpu_gfx["rptr_addr_hi"] & 0xFFFF
        if addr_lo == 0 and addr_hi == 0:
            return
        self._amdgpu_gpu_write(addr_lo | (addr_hi << 32), struct.pack("<I", rptr_dw))

    def _amdgpu_gfx_set_reg(self, op, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if count < 1:
            return False
        reg_index = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 1, label)
        if reg_index is None:
            return False
        starts = {
            AMDGPU_GFX_PACKET3_SET_CONFIG_REG: 0x2000,
            AMDGPU_GFX_PACKET3_SET_CONTEXT_REG: 0xA000,
            AMDGPU_GFX_PACKET3_SET_SH_REG: 0x2C00,
            AMDGPU_GFX_PACKET3_SET_UCONFIG_REG: 0xC000,
        }
        reg_base = starts[op] + (reg_index & 0xFFFF)
        bar = self.bars.get(5)
        for i in range(count):
            value = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2 + i, label)
            if value is None:
                return False
            reg_off = (reg_base + i) * 4
            if bar is not None and 0 <= reg_off and reg_off + 4 <= len(bar):
                put_u32(bar, reg_off, value)
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} set-reg base=0x{reg_base:x} count={count}",
                flush=True,
            )
        return True

    def _amdgpu_gfx_write_data(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if count < 3:
            return False
        control = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 1, label)
        dst_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
        dst_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
        if control is None or dst_lo is None or dst_hi is None:
            return False
        data_count = count - 2
        values = []
        for i in range(data_count):
            value = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 4 + i, label)
            if value is None:
                return False
            values.append(value)
        dst_sel = (control >> 8) & 0xF
        no_increment = (control & (1 << 16)) != 0
        if dst_sel == AMDGPU_GFX_WRITE_DATA_DST_REGISTER:
            bar = self.bars.get(5)
            for i, value in enumerate(values):
                reg_off = (dst_lo + (0 if no_increment else i)) * 4
                if bar is not None and 0 <= reg_off and reg_off + 4 <= len(bar):
                    put_u32(bar, reg_off, value)
        elif dst_sel in (
            AMDGPU_GFX_WRITE_DATA_DST_MEMORY_SYNC,
            AMDGPU_GFX_WRITE_DATA_DST_TC_L2,
            AMDGPU_GFX_WRITE_DATA_DST_MEMORY_ASYNC,
        ):
            dst = dst_lo | (dst_hi << 32)
            data = b"".join(struct.pack("<I", value) for value in values)
            if not self._amdgpu_gpu_write(dst, data):
                if self.args.trace_access:
                    print(
                        f"[vfio-fakegpu] amdgpu {label} write-data miss "
                        f"dst=0x{dst:x} count={data_count}",
                        flush=True,
                    )
                return False
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} write-data "
                f"dst_sel={dst_sel} dst=0x{(dst_lo | (dst_hi << 32)):x} "
                f"count={data_count}",
                flush=True,
            )
        return True

    def _amdgpu_gfx_wait_reg_mem(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if self.args.trace_access and count >= 5:
            control = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 1, label)
            addr_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
            addr_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
            value = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 4, label)
            mask = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 5, label)
            if None not in (control, addr_lo, addr_hi, value, mask):
                mem_space = (control >> 4) & 1
                func = control & 0x7
                detail = ""
                if mem_space:
                    addr = (addr_lo & 0xFFFFFFFC) | (addr_hi << 32)
                    data = self._amdgpu_gpu_read(addr, 4)
                    observed = None if data is None else struct.unpack_from("<I", data, 0)[0]
                    detail = " observed=miss" if observed is None else f" observed=0x{observed:08x}"
                print(
                    f"[vfio-fakegpu] amdgpu {label} wait-reg-mem "
                    f"func={func} value=0x{value:08x} mask=0x{mask:08x}{detail}",
                    flush=True,
                )
        return True

    def _amdgpu_gfx_copy_data(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if count < 4:
            return False
        control = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 1, label)
        src_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
        src_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
        dst_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 4, label)
        dst_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 5, label)
        if None in (control, src_lo, src_hi, dst_lo, dst_hi):
            return False
        src_sel = control & 0xF
        dst_sel = (control >> 8) & 0xF
        value = 0
        if src_sel == 0:
            bar = self.bars.get(5)
            reg_off = src_lo * 4
            if bar is not None and 0 <= reg_off and reg_off + 4 <= len(bar):
                value = struct.unpack_from("<I", bar, reg_off)[0]
        else:
            data = self._amdgpu_gpu_read(src_lo | (src_hi << 32), 4)
            if data is None:
                return False
            value = struct.unpack_from("<I", data, 0)[0]
        if dst_sel == 5:
            if not self._amdgpu_gpu_write(dst_lo | (dst_hi << 32), struct.pack("<I", value)):
                return False
        elif dst_sel == 0:
            bar = self.bars.get(5)
            reg_off = dst_lo * 4
            if bar is not None and 0 <= reg_off and reg_off + 4 <= len(bar):
                put_u32(bar, reg_off, value)
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} copy-data "
                f"src_sel={src_sel} dst_sel={dst_sel} value=0x{value:08x}",
                flush=True,
            )
        return True

    def _amdgpu_gfx_release_mem(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if count < 5:
            return False
        control = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
        addr_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
        addr_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 4, label)
        data_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 5, label)
        data_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 6, label)
        if None in (control, addr_lo, addr_hi, data_lo, data_hi):
            return False
        addr = (addr_lo & 0xFFFFFFFC) | (addr_hi << 32)
        data_sel = (control >> 29) & 0x7
        if data_sel == 1:
            data = struct.pack("<I", data_lo)
        elif data_sel == 2:
            data = struct.pack("<Q", data_lo | (data_hi << 32))
        else:
            data = b""
        if data and not self._amdgpu_gpu_write(addr, data):
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu {label} release-mem miss "
                    f"addr=0x{addr:x} data_sel={data_sel}",
                    flush=True,
                )
            return False
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} release-mem "
                f"addr=0x{addr:x} data=0x{(data_lo | (data_hi << 32)):x} "
                f"data_sel={data_sel}",
                flush=True,
            )
        int_sel = (control >> 24) & 0x7
        if int_sel:
            self._amdgpu_emit_eop_irq(label)
        return True

    def _amdgpu_gfx_map_queues(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if count < 5:
            return False
        queue_info = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
        mqd_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
        mqd_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 4, label)
        wptr_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 5, label)
        wptr_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 6, label)
        if None in (queue_info, mqd_lo, mqd_hi, wptr_lo, wptr_hi):
            return False
        doorbell_index = (queue_info >> 2) & 0x7FF
        mqd_addr = mqd_lo | (mqd_hi << 32)
        wptr_addr = wptr_lo | (wptr_hi << 32)
        self._amdgpu_hqd_from_mqd(doorbell_index, mqd_addr, wptr_addr)
        if self.args.trace_access:
            queue = (queue_info >> 13) & 0x7
            pipe = (queue_info >> 16) & 0x3
            me = (queue_info >> 18) & 0x3
            print(
                f"[vfio-fakegpu] amdgpu {label} map-queues "
                f"doorbell=0x{doorbell_index:x} me={me} pipe={pipe} queue={queue} "
                f"mqd=0x{mqd_addr:x} wptr=0x{wptr_addr:x}",
                flush=True,
            )
        return True

    def _amdgpu_compute_state(self):
        """Read the SET_SH_REG-deposited compute dispatch state from BAR5.

        Returns a dict with shader VA, workgroup thread dims, resource
        descriptors, and the first 16 USER_DATA scalar regs (kernarg ptr +
        descriptor table entries). Returns None if BAR5 isn't large enough."""
        bar5 = self.bars.get(5)
        if bar5 is None or AMDGPU_BAR5_COMPUTE_USER_DATA_0 + 64 > len(bar5):
            return None
        pgm_lo = struct.unpack_from("<I", bar5, AMDGPU_BAR5_COMPUTE_PGM_LO)[0]
        pgm_hi = struct.unpack_from("<I", bar5, AMDGPU_BAR5_COMPUTE_PGM_HI)[0]
        # COMPUTE_PGM_LO/HI store the shader byte address right-shifted by 8
        # (256-byte alignment). Recompose the full 40-bit GPU VA.
        shader_va = ((pgm_hi & 0xFF) << 40) | (pgm_lo << 8)
        return {
            "shader_va": shader_va,
            "num_thread_x": struct.unpack_from(
                "<I", bar5, AMDGPU_BAR5_COMPUTE_NUM_THREAD_X
            )[0] & 0xFFFF,
            "num_thread_y": struct.unpack_from(
                "<I", bar5, AMDGPU_BAR5_COMPUTE_NUM_THREAD_Y
            )[0] & 0xFFFF,
            "num_thread_z": struct.unpack_from(
                "<I", bar5, AMDGPU_BAR5_COMPUTE_NUM_THREAD_Z
            )[0] & 0xFFFF,
            "rsrc1": struct.unpack_from("<I", bar5, AMDGPU_BAR5_COMPUTE_PGM_RSRC1)[0],
            "rsrc2": struct.unpack_from("<I", bar5, AMDGPU_BAR5_COMPUTE_PGM_RSRC2)[0],
            "user_data": [
                struct.unpack_from(
                    "<I", bar5, AMDGPU_BAR5_COMPUTE_USER_DATA_0 + i * 4
                )[0]
                for i in range(16)
            ],
        }

    def _amdgpu_gfx_dispatch_direct(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        """PACKET3_DISPATCH_DIRECT — launch a compute workgroup grid.
        Layout: header, dim_x, dim_y, dim_z, dispatch_initiator.

        For now we don't *execute* the shader (that's the ../gpu repo's
        job). We extract the dispatch parameters, peek at the shader bytes
        through the VM walker, and log them so the path is visible. If the
        peek succeeds the bytes can later be handed to a GCN3 emulator."""
        if count < 3:
            return False
        dim_x = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 1, label)
        dim_y = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
        dim_z = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
        if None in (dim_x, dim_y, dim_z):
            return False
        initiator = None
        if count >= 4:
            initiator = self._amdgpu_gfx_read_dw(
                ring_base, ring_size_dw, rptr + 4, label
            )
        st = self._amdgpu_compute_state()
        if st is None:
            return True
        shader_va = st["shader_va"]
        # Compute IBs run with the same VM context as the IB itself.
        peek_bytes = max(16, self.args.amdgpu_shader_peek_bytes)
        peek = self._amdgpu_gpu_read(shader_va, peek_bytes) if shader_va else None
        peek_hex = peek[:16].hex() if peek else "n/a"
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} dispatch-direct "
                f"grid={dim_x}x{dim_y}x{dim_z} "
                f"tg={st['num_thread_x']}x{st['num_thread_y']}x{st['num_thread_z']} "
                f"shader_va=0x{shader_va:x} rsrc1=0x{st['rsrc1']:08x} "
                f"rsrc2=0x{st['rsrc2']:08x} "
                f"user_data[0..3]={[hex(x) for x in st['user_data'][:4]]} "
                f"initiator={initiator} shader_first16={peek_hex}",
                flush=True,
            )
        if peek and self.args.amdgpu_dispatch_dump_dir:
            self._amdgpu_dispatch_dump(
                label, dim_x, dim_y, dim_z, st, peek, initiator
            )
        return True

    def _amdgpu_dispatch_dump(self, label, dim_x, dim_y, dim_z, st, shader_bytes, initiator):
        """Write a self-contained dispatch dump: shader bytes + JSON metadata.

        Layout per dispatch (atomically named):
          dispatch_NNN.json — grid, threadgroup, rsrc, user_data, vmid
          shader_NNN.bin    — raw shader bytes read from guest memory

        This is the hand-off format an ISA emulator (e.g. ../gpu's Gpu.AmdEmu)
        would consume: load shader_NNN.bin as the GCN3 program, read JSON for
        the kernel parameters, walk USER_DATA[0..15] to find kernarg pointers
        (which in turn point into guest RAM the emulator can also read)."""
        import json
        import os as os_mod
        os_mod.makedirs(self.args.amdgpu_dispatch_dump_dir, exist_ok=True)
        if not hasattr(self, "_amdgpu_dispatch_counter"):
            self._amdgpu_dispatch_counter = 0
        idx = self._amdgpu_dispatch_counter
        self._amdgpu_dispatch_counter += 1
        base = os_mod.path.join(
            self.args.amdgpu_dispatch_dump_dir, f"dispatch_{idx:04d}"
        )
        with open(base + ".bin", "wb") as fh:
            fh.write(shader_bytes)
        # If USER_DATA[0:1] looks like a GPU VA in the user VM aperture
        # (anything below the GART aperture and not in the BAR-mapped VRAM
        # region), dump the page at that VA — an ISA emulator that wants to
        # execute the shader's s_load_* needs to know what the kernarg buffer
        # contains.
        karg_lo = st["user_data"][0]
        karg_hi = st["user_data"][1]
        karg_va = (karg_hi << 32) | karg_lo
        karg_dump_path = None
        karg_bytes = None
        if karg_va and karg_va < AMDGPU_GART_START:
            karg_bytes = self._amdgpu_gpu_read(karg_va, 4096)
            if karg_bytes is not None:
                karg_dump_path = base + ".kernarg.bin"
                with open(karg_dump_path, "wb") as fh:
                    fh.write(karg_bytes)
        meta = {
            "ring": label,
            "vmid": self.amdgpu_current_vmid,
            "shader_va": st["shader_va"],
            "shader_size": len(shader_bytes),
            "grid_x": dim_x,
            "grid_y": dim_y,
            "grid_z": dim_z,
            "threadgroup_x": st["num_thread_x"],
            "threadgroup_y": st["num_thread_y"],
            "threadgroup_z": st["num_thread_z"],
            "compute_pgm_rsrc1": st["rsrc1"],
            "compute_pgm_rsrc2": st["rsrc2"],
            "user_data": st["user_data"],
            "kernarg_va": karg_va if karg_dump_path else None,
            "kernarg_size": len(karg_bytes) if karg_bytes else 0,
            "kernarg_bin": (
                os_mod.path.basename(karg_dump_path) if karg_dump_path else None
            ),
            "dispatch_initiator": initiator,
            "isa": "amdgcn-gfx803",
            "format": 1,
        }
        with open(base + ".json", "w") as fh:
            json.dump(meta, fh, indent=2)
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} dispatch-dump idx={idx} "
                f"base={base} bytes={len(shader_bytes)}",
                flush=True,
            )

    def _amdgpu_gfx_dispatch_indirect(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        """PACKET3_DISPATCH_INDIRECT — workgroup count read from memory.
        For now we just log the parameter buffer address; same caveat as
        dispatch_direct, no actual shader execution."""
        if count < 1:
            return False
        param_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 1, label)
        param_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
        initiator = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
        if None in (param_lo, param_hi, initiator):
            return False
        param_addr = (param_lo & 0xFFFFFFFC) | (param_hi << 32)
        st = self._amdgpu_compute_state()
        shader_va = st["shader_va"] if st else 0
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} dispatch-indirect "
                f"param_addr=0x{param_addr:x} "
                f"shader_va=0x{shader_va:x} initiator=0x{initiator:08x}",
                flush=True,
            )
        return True

    def _amdgpu_gfx_indirect_buffer(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if count < 2:
            return False
        addr_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 1, label)
        addr_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
        control = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
        if addr_lo is None or addr_hi is None or control is None:
            return False
        ib_addr = (addr_lo & 0xFFFFFFFC) | ((addr_hi & 0xFFFF) << 32)
        length_dw = control & 0xFFFFF
        # PACKET3_INDIRECT_BUFFER control[27:24] = VMID. The kernel encodes the
        # caller's VMID here so the IB can be fetched from the right VM
        # context. VMID 0 means "use the ring's currently bound VM".
        vmid = (control >> 24) & 0xF
        if length_dw == 0 or length_dw > 4096:
            return False
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} indirect "
                f"addr=0x{ib_addr:x} length={length_dw} vmid={vmid}",
                flush=True,
            )
        prev_vmid = self.amdgpu_current_vmid
        self.amdgpu_current_vmid = vmid
        try:
            ok = self._amdgpu_process_gfx_stream(
                ib_addr, length_dw, 0, length_dw, label
            ) is not None
        finally:
            self.amdgpu_current_vmid = prev_vmid
        return ok

    def _amdgpu_gfx_event_write_eop(self, count, ring_base, ring_size_dw, rptr, label="gfx"):
        if count < 4:
            return False
        addr_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 2, label)
        control = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 3, label)
        data_lo = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 4, label)
        data_hi = self._amdgpu_gfx_read_dw(ring_base, ring_size_dw, rptr + 5, label)
        if None in (addr_lo, control, data_lo, data_hi):
            return False
        addr = (addr_lo & 0xFFFFFFFC) | ((control & 0xFFFF) << 32)
        data_sel = (control >> 29) & 0x7
        if data_sel == 1:
            data = struct.pack("<I", data_lo)
        elif data_sel == 2:
            data = struct.pack("<Q", data_lo | (data_hi << 32))
        else:
            data = b""
        if data and not self._amdgpu_gpu_write(addr, data):
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] amdgpu {label} eop miss "
                    f"addr=0x{addr:x} data_sel={data_sel}",
                    flush=True,
                )
            return False
        if self.args.trace_access:
            print(
                f"[vfio-fakegpu] amdgpu {label} eop "
                f"addr=0x{addr:x} data=0x{(data_lo | (data_hi << 32)):x} "
                f"data_sel={data_sel}",
                flush=True,
            )
        int_sel = (control >> 24) & 0x7
        if int_sel:
            self._amdgpu_emit_eop_irq(label)
        return True

    def _amdgpu_gpu_read(self, addr, count):
        # When a userspace IB is executing, addresses are GPU VAs in the user
        # VM. BAR-mapped VRAM uses kernel physical offsets that *also* fit in
        # the [0..VRAM_SIZE) range, so resolving VMID > 0 reads via BAR0 would
        # silently return zeros from the wrong namespace. Try the VM walker
        # first for user contexts.
        if self.amdgpu_current_vmid > 0:
            dma_addr = self._amdgpu_translate_vm(addr, self.amdgpu_current_vmid)
            if dma_addr is not None:
                return self._dma_read(dma_addr, count)
        bar = self.bars.get(VFIO_PCI_BAR0_REGION_INDEX)
        if bar is not None and 0 <= addr and addr + count <= len(bar):
            return bytes(bar[addr : addr + count])
        dma_addr = self._amdgpu_translate_gart(addr)
        if dma_addr is None:
            dma_addr = self._amdgpu_translate_vm(addr, self.amdgpu_current_vmid)
            if dma_addr is None:
                return None
        return self._dma_read(dma_addr, count)

    def _amdgpu_gpu_write(self, addr, data):
        if self.amdgpu_current_vmid > 0:
            dma_addr = self._amdgpu_translate_vm(addr, self.amdgpu_current_vmid)
            if dma_addr is not None:
                return self._dma_write(dma_addr, data)
        bar = self.bars.get(VFIO_PCI_BAR0_REGION_INDEX)
        if bar is not None and 0 <= addr and addr + len(data) <= len(bar):
            bar[addr : addr + len(data)] = data
            return True
        dma_addr = self._amdgpu_translate_gart(addr)
        if dma_addr is None:
            dma_addr = self._amdgpu_translate_vm(addr, self.amdgpu_current_vmid)
            if dma_addr is None:
                return False
        return self._dma_write(dma_addr, data)

    # ------------------------------------------------------------------
    # Per-VM (amdgpu_vm) page-table walker.
    #
    # Polaris VI uses 2-level page tables with vm_size=64GB, block_size=10.
    # VA layout:
    #   bits [35:22] = PD index   (14 bits, 16384 entries)
    #   bits [21:12] = PT index   (10 bits, 1024 entries)
    #   bits [11:0]  = page offset
    #
    # mmVM_CONTEXTn_PAGE_TABLE_BASE_ADDR (dword reg 0x546 + n) stores the PD
    # physical address shifted right by 12 (i.e. page frame number).
    #
    # PDE and PTE both encode physical/next-level address in the top bits
    # with valid bit at [0]. We accept either VRAM-resident (BAR-mapped) or
    # system memory (DMA-mapped) tables.
    # ------------------------------------------------------------------
    _AMDGPU_VM_REG_BASE = 0x546  # mmVM_CONTEXT0_PAGE_TABLE_BASE_ADDR (dwords)
    _AMDGPU_VM_VMID_COUNT = 16
    _AMDGPU_VM_PD_INDEX_SHIFT = 22
    _AMDGPU_VM_PD_INDEX_MASK = (1 << 14) - 1
    _AMDGPU_VM_PT_INDEX_SHIFT = 12
    _AMDGPU_VM_PT_INDEX_MASK = (1 << 10) - 1
    _AMDGPU_VM_PAGE_MASK = (1 << 12) - 1
    _AMDGPU_VM_VALID = 1 << 0
    _AMDGPU_VM_ADDR_MASK = 0x0000FFFFFFFFF000

    def _amdgpu_vm_read_entry(self, addr):
        """Read one 8-byte PDE/PTE. Tries BAR-mapped VRAM first, then GART, then DMA."""
        bar = self.bars.get(VFIO_PCI_BAR0_REGION_INDEX)
        if bar is not None and 0 <= addr and addr + 8 <= len(bar):
            return struct.unpack_from("<Q", bar, addr)[0]
        dma_addr = self._amdgpu_translate_gart(addr)
        if dma_addr is not None:
            data = self._dma_read(dma_addr, 8)
            if data is None:
                return None
            return struct.unpack_from("<Q", data, 0)[0]
        # Some configurations place PT pages in system memory directly; fall
        # through and try interpreting the address itself as a guest-physical.
        data = self._dma_read(addr, 8)
        if data is None:
            return None
        return struct.unpack_from("<Q", data, 0)[0]

    def _amdgpu_vm_log_miss(self, reason, va, vmid, detail=None):
        if not self.args.trace_access:
            return
        key = (reason, vmid, va & ~self._AMDGPU_VM_PAGE_MASK)
        if key in self.amdgpu_vm_miss_log or len(self.amdgpu_vm_miss_log) >= 64:
            return
        self.amdgpu_vm_miss_log.add(key)
        tail = f" {detail}" if detail else ""
        print(
            f"[vfio-fakegpu] amdgpu vm-{reason} vmid={vmid} va=0x{va:x}{tail}",
            flush=True,
        )

    def _amdgpu_try_pd_walk(self, va, pd_base):
        """Walk one specific PD address. Returns guest-physical or None."""
        if pd_base == 0:
            return None
        pd_index = (va >> self._AMDGPU_VM_PD_INDEX_SHIFT) & self._AMDGPU_VM_PD_INDEX_MASK
        pt_index = (va >> self._AMDGPU_VM_PT_INDEX_SHIFT) & self._AMDGPU_VM_PT_INDEX_MASK
        page_off = va & self._AMDGPU_VM_PAGE_MASK
        pde = self._amdgpu_vm_read_entry(pd_base + pd_index * 8)
        if pde is None or (pde & self._AMDGPU_VM_VALID) == 0:
            return None
        pt_base = pde & self._AMDGPU_VM_ADDR_MASK
        pte = self._amdgpu_vm_read_entry(pt_base + pt_index * 8)
        if pte is None or (pte & self._AMDGPU_VM_VALID) == 0:
            return None
        return (pte & self._AMDGPU_VM_ADDR_MASK) + page_off

    def _amdgpu_translate_vm(self, va, vmid):
        """Resolve user-VM GPU VA to guest-physical.

        On gfx_v8 the relationship between the IB packet's vmid field and the
        VM_CONTEXT register slot the kernel actually programmed is offset by
        the GFX hub base (and not simply `vmid << 24` → register `0x546 +
        vmid`). Rather than reverse-engineer the per-hub offset, try the
        requested vmid first, then sweep every distinct PD pfn the kernel has
        recorded across the 16 VM_CONTEXT registers and pick the first one
        whose page-table walk succeeds for this VA.
        """
        bar5 = self.bars.get(5)
        if bar5 is None:
            return None
        # Try the explicitly-requested vmid first.
        if 0 <= vmid < self._AMDGPU_VM_VMID_COUNT:
            reg_off = (self._AMDGPU_VM_REG_BASE + vmid) * 4
            if reg_off + 4 <= len(bar5):
                pd_pfn = struct.unpack_from("<I", bar5, reg_off)[0]
                phys = self._amdgpu_try_pd_walk(va, pd_pfn << 12)
                if phys is not None:
                    return phys
        # Fall back: sweep all VM_CONTEXTs, return the first valid translation.
        seen = set()
        for v in range(self._AMDGPU_VM_VMID_COUNT):
            off = (self._AMDGPU_VM_REG_BASE + v) * 4
            if off + 4 > len(bar5):
                continue
            p = struct.unpack_from("<I", bar5, off)[0]
            if not p or p in seen:
                continue
            seen.add(p)
            phys = self._amdgpu_try_pd_walk(va, p << 12)
            if phys is not None:
                if (
                    self.args.trace_access
                    and ("vm-resolved", va & ~0xFFF) not in self.amdgpu_vm_miss_log
                ):
                    self.amdgpu_vm_miss_log.add(("vm-resolved", va & ~0xFFF))
                    print(
                        f"[vfio-fakegpu] amdgpu vm-resolved va=0x{va:x} "
                        f"vmid-hint={vmid} pd=0x{p << 12:x} phys=0x{phys:x}",
                        flush=True,
                    )
                return phys
        self._amdgpu_vm_log_miss("no-mapping", va, vmid)
        return None

    def _amdgpu_translate_gart(self, addr):
        if not (AMDGPU_GART_START <= addr < AMDGPU_GART_START + AMDGPU_GART_SIZE):
            return None
        bar = self.bars.get(VFIO_PCI_BAR0_REGION_INDEX)
        if bar is None:
            return None
        page_index = (addr - AMDGPU_GART_START) // AMDGPU_GPU_PAGE_SIZE
        page_offset = addr & (AMDGPU_GPU_PAGE_SIZE - 1)
        pte_off = self.amdgpu_gart_table_off + page_index * 8
        if pte_off + 8 > len(bar):
            self._amdgpu_log_gart_miss("pte-oob", addr, page_index, None)
            return None
        pte = struct.unpack_from("<Q", bar, pte_off)[0]
        if (pte & AMDGPU_PTE_VALID) == 0:
            self._amdgpu_log_gart_miss("pte-invalid", addr, page_index, pte)
            return None
        return (pte & AMDGPU_PTE_ADDR_MASK) + page_offset

    def _amdgpu_log_gart_miss(self, reason, addr, page_index, pte):
        if not self.args.trace_access:
            return
        key = (reason, page_index)
        if key in self.amdgpu_gart_miss_log or len(self.amdgpu_gart_miss_log) >= 64:
            return
        self.amdgpu_gart_miss_log.add(key)
        pte_text = "none" if pte is None else f"0x{pte:016x}"
        print(
            f"[vfio-fakegpu] amdgpu gart-{reason} gpu=0x{addr:x} "
            f"page=0x{page_index:x} pte={pte_text}",
            flush=True,
        )

    def _dma_find(self, address, count, require_mmap=False):
        for entry in self.dma_maps:
            if address >= entry["address"] and address + count <= entry["address"] + entry["size"]:
                if entry["mmap"] is not None or not require_mmap:
                    return entry
        return None

    def _dma_read(self, address, count):
        entry = self._dma_find(address, count)
        if entry is None:
            self._amdgpu_log_dma("read-unmapped", address, count)
            return None
        if entry["mmap"] is not None:
            offset = entry["delta"] + (address - entry["address"])
            return bytes(entry["mmap"][offset : offset + count])
        try:
            self._amdgpu_log_dma("read-request", address, count)
            payload = self._client_request(
                VFIO_USER_DMA_READ, struct.pack("<QQ", address, count)
            )
        except OSError as ex:
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] dma-read failed addr=0x{address:x} "
                    f"count={count} errno={ex.errno}",
                    flush=True,
                )
            return None
        if len(payload) < 12:
            self._amdgpu_log_dma("read-short-reply", address, count, len(payload))
            return None
        reply_addr, reply_count = struct.unpack_from("<QI", payload, 0)
        data = payload[12 : 12 + reply_count]
        if reply_addr == address and reply_count == count and len(data) == count:
            self._amdgpu_log_dma("read-reply", address, count, data[:4].hex())
            return data
        if len(payload) >= 16:
            reply_addr64, reply_count64 = struct.unpack_from("<QQ", payload, 0)
            data64 = payload[16 : 16 + reply_count64]
            if (
                reply_addr64 == address
                and reply_count64 == count
                and len(data64) == count
            ):
                self._amdgpu_log_dma("read-reply", address, count, data64[:4].hex())
                return data64
        else:
            reply_addr64 = reply_addr
            reply_count64 = reply_count
            data64 = data
        if reply_addr != address or reply_count != count or len(data) != count:
            self._amdgpu_log_dma(
                "read-bad-reply",
                address,
                count,
                f"addr=0x{reply_addr64:x} count={reply_count64} len={len(data64)}",
            )
        return None

    def _dma_write(self, address, data):
        entry = self._dma_find(address, len(data))
        if entry is None:
            self._amdgpu_log_dma("write-unmapped", address, len(data))
            return False
        if entry["mmap"] is not None:
            offset = entry["delta"] + (address - entry["address"])
            entry["mmap"][offset : offset + len(data)] = data
            return True
        try:
            self._amdgpu_log_dma("write-request", address, len(data))
            payload = self._client_request(
                VFIO_USER_DMA_WRITE, struct.pack("<QQ", address, len(data)) + data
            )
        except OSError as ex:
            if self.args.trace_access:
                print(
                    f"[vfio-fakegpu] dma-write failed addr=0x{address:x} "
                    f"count={len(data)} errno={ex.errno}",
                    flush=True,
                )
            return False
        if len(payload) == 0:
            self._amdgpu_log_dma("write-reply-empty", address, len(data))
            return True
        if len(payload) < 12:
            self._amdgpu_log_dma("write-short-reply", address, len(data), len(payload))
            return False
        reply_addr, reply_count = struct.unpack_from("<QI", payload, 0)
        ok = reply_addr == address and reply_count == len(data)
        self._amdgpu_log_dma(
            "write-reply" if ok else "write-bad-reply",
            address,
            len(data),
            f"addr=0x{reply_addr:x} count={reply_count}",
        )
        return ok

    def _amdgpu_log_dma(self, kind, address, count, detail=None):
        if not self.args.trace_access or self.amdgpu_dma_log_count >= 64:
            return
        suffix = "" if detail is None else f" {detail}"
        print(
            f"[vfio-fakegpu] dma-{kind} addr=0x{address:x} count={count}{suffix}",
            flush=True,
        )
        self.amdgpu_dma_log_count += 1

    def _i915_scanout_write(self, off, data):
        self._i915_ggtt_write(off, data)
        self._i915_plane_write(off, data)
        self._i915_dsb_write(off, data)

    def _i915_ggtt_write(self, off, data):
        end = off + len(data)
        table_start = I915_GGTT_BASE
        table_end = I915_GGTT_BASE + I915_GGTT_SIZE
        if end <= table_start or off >= table_end:
            return

        first = max(off, table_start)
        last = min(end, table_end)
        pte_off = table_start + ((first - table_start) // I915_GGTT_PTE_SIZE) * I915_GGTT_PTE_SIZE
        while pte_off < last:
            if pte_off + I915_GGTT_PTE_SIZE <= len(self.bar):
                pte = struct.unpack_from("<Q", self.bar, pte_off)[0]
                page = (pte_off - table_start) // I915_GGTT_PTE_SIZE
                if pte & I915_GGTT_PTE_VALID:
                    self.i915_ggtt[page] = pte & I915_GGTT_PTE_ADDR_MASK
                else:
                    self.i915_ggtt.pop(page, None)
                if self.args.trace_access and self.i915_ggtt_log_count < 32:
                    print(
                        f"[vfio-fakegpu] i915 ggtt-pte page=0x{page:x} "
                        f"pte=0x{pte:016x}",
                        flush=True,
                    )
                    self.i915_ggtt_log_count += 1
            pte_off += I915_GGTT_PTE_SIZE

    def _i915_plane_write(self, off, data):
        end = off + len(data)
        for reg_off, (pipe, plane, name) in I915_PLANE_REGS.items():
            if off <= reg_off and reg_off + 4 <= end:
                value = struct.unpack_from("<I", self.bar, reg_off)[0]
                state = self.i915_planes.setdefault((pipe, plane), {})
                state[name] = value
                if (
                    self.args.trace_access
                    and self.i915_plane_log_count < 64
                    and name in {"ctl", "stride", "size", "surf", "offset"}
                    and value != 0
                ):
                    pipe_name = chr(ord("A") + pipe)
                    print(
                        f"[vfio-fakegpu] i915 plane pipe={pipe_name} "
                        f"plane={plane + 1} {name}=0x{value:08x}",
                        flush=True,
                    )
                    self.i915_plane_log_count += 1

    def _i915_dsb_write(self, off, data):
        end = off + len(data)
        for reg_off, (pipe, dsb_id, name) in I915_DSB_REGS.items():
            if off <= reg_off and reg_off + 4 <= end:
                value = struct.unpack_from("<I", self.bar, reg_off)[0]
                if self.args.trace_access and self.i915_dsb_log_count < 32:
                    print(
                        f"[vfio-fakegpu] i915 dsb pipe={chr(ord('A') + pipe)} "
                        f"id={dsb_id} {name}=0x{value:08x}",
                        flush=True,
                    )
                    self.i915_dsb_log_count += 1
                if name == "tail":
                    self._i915_execute_dsb(pipe, dsb_id, "tail")

    def _i915_execute_dsb(self, pipe, dsb_id, reason):
        base = I915_DSB_BASE + pipe * I915_DSB_PIPE_STRIDE + dsb_id * I915_DSB_ID_STRIDE
        head = get_u32(self.bar, base + I915_DSB_HEAD_OFF)
        tail = get_u32(self.bar, base + I915_DSB_TAIL_OFF)
        if tail <= head:
            return
        key = (pipe, dsb_id, head, tail)
        if key in self.i915_dsb_exec_stack:
            return
        self.i915_dsb_exec_stack.add(key)
        try:
            data = self._i915_ggtt_read(head, tail - head)
            if not data:
                return
            if self.args.trace_access and self.i915_dsb_log_count < 32:
                print(
                    f"[vfio-fakegpu] i915 dsb-exec {reason} "
                    f"pipe={chr(ord('A') + pipe)} id={dsb_id} "
                    f"head=0x{head:x} tail=0x{tail:x} bytes={len(data)}",
                    flush=True,
                )
                self.i915_dsb_log_count += 1
            self._i915_parse_dsb(data)
            if base + I915_DSB_CURRENT_HEAD_OFF + 4 <= len(self.bar):
                put_u32(self.bar, base + I915_DSB_CURRENT_HEAD_OFF, tail)
            if base + I915_DSB_INTERRUPT_OFF + 4 <= len(self.bar):
                put_u32(self.bar, base + I915_DSB_INTERRUPT_OFF, 1)
        finally:
            self.i915_dsb_exec_stack.discard(key)

    def _i915_parse_dsb(self, data):
        pos = 0
        while pos + 8 <= len(data):
            ldw, udw = struct.unpack_from("<II", data, pos)
            opcode = udw >> I915_DSB_OPCODE_SHIFT
            reg = udw & I915_DSB_REG_VALUE_MASK
            if opcode == I915_DSB_OPCODE_NOOP:
                pos += 8
            elif opcode == I915_DSB_OPCODE_MMIO_WRITE:
                self._i915_apply_dsb_mmio_write(reg, ldw)
                pos += 8
            elif opcode == I915_DSB_OPCODE_INDEXED_WRITE:
                count = ldw
                values_off = pos + 8
                for index in range(count):
                    value_off = values_off + index * 4
                    if value_off + 4 > len(data):
                        break
                    value = struct.unpack_from("<I", data, value_off)[0]
                    self._i915_apply_dsb_mmio_write(reg + index * 4, value)
                pos = values_off + ((count + 1) & ~1) * 4
            elif opcode == I915_DSB_OPCODE_GOSUB:
                head_tail = ((udw & I915_DSB_REG_VALUE_MASK) << 32) | ldw
                head = (head_tail >> I915_DSB_GOSUB_HEAD_SHIFT) << 6
                tail = (head_tail & I915_DSB_GOSUB_TAIL_MASK) << 6
                sub = self._i915_ggtt_read(head, tail - head) if tail > head else None
                if sub:
                    self._i915_parse_dsb(sub)
                pos += 8
            else:
                pos += 8

    def _i915_apply_dsb_mmio_write(self, reg, value):
        if reg + 4 > len(self.bar):
            return
        put_u32(self.bar, reg, value)
        data = struct.pack("<I", value)
        self._i915_plane_write(reg, data)
        self._i915_dsb_write(reg, data)

    def _i915_try_scanout_sample(self, reason):
        if self.saw_pixels:
            return True
        for key in sorted(self.i915_planes):
            if self._i915_sample_plane(key, self.i915_planes[key], reason):
                return True
        if self._i915_try_fb_write_sample(reason):
            return True
        if self.args.trace_access and reason == "finish" and not self.i915_scanout_logged:
            active = []
            for (pipe, plane), state in sorted(self.i915_planes.items()):
                if state.get("ctl", 0) & I915_PLANE_CTL_ENABLE:
                    active.append(f"{chr(ord('A') + pipe)}{plane + 1}")
            print(
                f"[vfio-fakegpu] i915 scanout no pixels active={','.join(active) or '-'} "
                f"ggtt_entries={len(self.i915_ggtt)}",
                flush=True,
            )
            self.i915_scanout_logged = True
        return False

    def _i915_try_fb_write_sample(self, reason):
        for page, phys in sorted(self.i915_ggtt.items()):
            address = page * I915_GGTT_PAGE_SIZE
            data = self._i915_ggtt_read(address, I915_GGTT_PAGE_SIZE)
            sig_off, sig_kind = self._i915_find_fb_signature(data)
            if sig_off is None:
                continue
            secondary = self._i915_ggtt_read(
                address + sig_off + I915_FB_WRITE_SECONDARY_OFFSET,
                len(I915_FB_WRITE_SECONDARY_SIGNATURE),
            )
            if secondary == I915_FB_WRITE_SECONDARY_SIGNATURE:
                sig_kind = "dual"
            sample = self._i915_ggtt_read(address + sig_off, 16 * 1024)
            if sample is None:
                sample = self._i915_ggtt_read(address + sig_off, I915_GGTT_PAGE_SIZE)
            if not sample:
                continue
            checksum, nonzero = sample_checksum(sample, 0, len(sample))
            if nonzero == 0:
                continue
            self.saw_pixels = True
            self.last_checksum = checksum
            self.last_nonzero = nonzero
            print(
                f"[vfio-fakegpu] i915 fb-write {reason} ggtt=0x{address + sig_off:x} "
                f"phys=0x{phys + sig_off:x} signature={sig_kind} "
                f"checksum=0x{checksum:08x} "
                f"samples={nonzero}",
                flush=True,
            )
            return True
        if reason == "finish":
            return self._i915_try_dma_fb_write_sample(reason)
        return False

    def _i915_find_fb_signature(self, data):
        if not data:
            return None, None
        pos = data.find(I915_FB_WRITE_SIGNATURE)
        while pos != -1:
            second = pos + I915_FB_WRITE_SECONDARY_OFFSET
            if (
                second + len(I915_FB_WRITE_SECONDARY_SIGNATURE) <= len(data)
                and data[second : second + len(I915_FB_WRITE_SECONDARY_SIGNATURE)]
                == I915_FB_WRITE_SECONDARY_SIGNATURE
            ):
                return pos, "dual"
            return pos, "primary"
        return None, None

    def _i915_try_dma_fb_write_sample(self, reason):
        for entry in self.dma_maps:
            view = entry.get("mmap")
            if view is None:
                continue
            start = entry["delta"]
            end = start + entry["size"]
            pos = view.find(I915_FB_WRITE_SIGNATURE, start, end)
            while pos != -1:
                sig_kind = "primary"
                second = pos + I915_FB_WRITE_SECONDARY_OFFSET
                if (
                    second + len(I915_FB_WRITE_SECONDARY_SIGNATURE) <= end
                    and view[
                        second : second + len(I915_FB_WRITE_SECONDARY_SIGNATURE)
                    ]
                    == I915_FB_WRITE_SECONDARY_SIGNATURE
                ):
                    sig_kind = "dual"
                phys = entry["address"] + (pos - start)
                if sig_kind != "dual":
                    if (
                        self.args.trace_access
                        and self.i915_fb_write_weak_log_count < 8
                    ):
                        print(
                            f"[vfio-fakegpu] i915 fb-write weak-candidate "
                            f"{reason} ram=0x{phys:x} signature={sig_kind}",
                            flush=True,
                        )
                        self.i915_fb_write_weak_log_count += 1
                    pos = view.find(I915_FB_WRITE_SIGNATURE, pos + 1, end)
                    continue
                sample_len = min(16 * 1024, end - pos)
                if sample_len > 0:
                    sample = bytes(view[pos : pos + sample_len])
                    checksum, nonzero = sample_checksum(sample, 0, len(sample))
                    if nonzero != 0:
                        ggtt = self._i915_ggtt_address_for_phys(phys)
                        ggtt_text = "-" if ggtt is None else f"0x{ggtt:x}"
                        self.saw_pixels = True
                        self.last_checksum = checksum
                        self.last_nonzero = nonzero
                        print(
                            f"[vfio-fakegpu] i915 fb-write {reason} ram=0x{phys:x} "
                            f"ggtt={ggtt_text} signature={sig_kind} "
                            f"checksum=0x{checksum:08x} samples={nonzero}",
                            flush=True,
                        )
                        return True
                pos = view.find(I915_FB_WRITE_SIGNATURE, pos + 1, end)
        return False

    def _i915_ggtt_address_for_phys(self, phys):
        page_phys = phys & ~(I915_GGTT_PAGE_SIZE - 1)
        page_off = phys & (I915_GGTT_PAGE_SIZE - 1)
        for page, candidate in sorted(self.i915_ggtt.items()):
            if candidate == page_phys:
                return page * I915_GGTT_PAGE_SIZE + page_off
        return None

    def _i915_sample_plane(self, key, state, reason):
        ctl = state.get("ctl", 0)
        if (ctl & I915_PLANE_CTL_ENABLE) == 0:
            return False
        surf = state.get("surf", 0) & I915_PLANE_SURF_ADDR_MASK
        if surf == 0:
            return False

        size = state.get("size", 0)
        width = (size & 0xFFFF) + 1 if size else self.width
        height = ((size >> 16) & 0xFFFF) + 1 if size else self.height
        stride_units = state.get("stride", 0) & I915_PLANE_STRIDE_MASK
        tiled = ctl & I915_PLANE_CTL_TILED_MASK
        if tiled == I915_PLANE_CTL_TILED_LINEAR and stride_units:
            stride = stride_units * 64
            sample_len = min(max(stride * min(height, 16), I915_GGTT_PAGE_SIZE), 256 * 1024)
        else:
            stride = stride_units
            sample_len = 256 * 1024

        data = self._i915_ggtt_read(surf, sample_len)
        if not data:
            return False
        checksum, nonzero = sample_checksum(data, 0, len(data))
        if nonzero == 0:
            return False

        self.saw_pixels = True
        self.last_checksum = checksum
        self.last_nonzero = nonzero
        pipe, plane = key
        pipe_name = chr(ord("A") + pipe)
        fmt = ctl & I915_PLANE_CTL_FORMAT_MASK
        print(
            f"[vfio-fakegpu] i915 scanout {reason} pipe={pipe_name} plane={plane + 1} "
            f"ggtt=0x{surf:x} size={width}x{height} stride={stride} "
            f"tiled=0x{tiled:x} fmt=0x{fmt:x} checksum=0x{checksum:08x} "
            f"samples={nonzero}",
            flush=True,
        )
        return True

    def _i915_ggtt_read(self, address, count):
        data = bytearray()
        cursor = address
        remaining = count
        while remaining > 0:
            page = cursor // I915_GGTT_PAGE_SIZE
            page_off = cursor % I915_GGTT_PAGE_SIZE
            phys = self.i915_ggtt.get(page)
            if phys is None:
                if self.args.trace_access and not self.i915_scanout_logged:
                    print(
                        f"[vfio-fakegpu] i915 scanout missing ggtt page=0x{page:x}",
                        flush=True,
                    )
                    self.i915_scanout_logged = True
                return None
            chunk = min(remaining, I915_GGTT_PAGE_SIZE - page_off)
            page_data = self._dma_read(phys + page_off, chunk)
            if page_data is None:
                return None
            data.extend(page_data)
            cursor += chunk
            remaining -= chunk
        return bytes(data)

    def _i915_forcewake_write(self, off, data):
        end = off + len(data)
        for req_off, ack_off in I915_FORCEWAKE_REQ_ACK.items():
            if off <= req_off and req_off + 4 <= end:
                value = struct.unpack_from("<I", data, req_off - off)[0]
                mask = (value >> 16) & 0xFFFF
                bits = value & 0xFFFF
                old = self.i915_forcewake_ack.get(ack_off, 0)
                new = (old & ~mask) | (bits & mask)
                self.i915_forcewake_ack[ack_off] = new
                if ack_off + 4 <= len(self.bar):
                    put_u32(self.bar, ack_off, new)

    def _i915_reset_write(self, off, data):
        end = off + len(data)
        for reg in I915_RESET_CTL_REGS:
            if off <= reg and reg + 4 <= end:
                value = struct.unpack_from("<I", data, reg - off)[0]
                mask = (value >> 16) & 0xFFFF
                bits = value & 0xFFFF
                old = self.i915_reset_ctl.get(reg, 0)
                new = (old & ~mask) | (bits & mask)
                if mask & 1 != 0:
                    if bits & 1 != 0:
                        # Hardware acknowledges a reset request by setting READY_TO_RESET.
                        new = (new & ~1) | 2
                    else:
                        new &= ~1
                self.i915_reset_ctl[reg] = new
                put_u32(self.bar, reg, new)
        for reg in I915_SELF_CLEAR_REGS:
            if off <= reg and reg + 4 <= end:
                put_u32(self.bar, reg, 0)

    def _i915_power_well_write(self, off, data):
        end = off + len(data)
        for reg in I915_POWER_WELL_CTL_REGS:
            if off <= reg and reg + 4 <= end:
                value = struct.unpack_from("<I", data, reg - off)[0]
                # i915 writes request bits and then polls adjacent state bits.
                # Treat every requested well as immediately powered.
                state = value | ((value & 0x55555555) << 1) | ((value & 0xAAAAAAAA) >> 1)
                put_u32(self.bar, reg, state)

    def _i915_dbuf_write(self, off, data):
        end = off + len(data)
        for reg in I915_DBUF_CTL_REGS:
            if off <= reg and reg + 4 <= end:
                value = struct.unpack_from("<I", data, reg - off)[0]
                if value & I915_DBUF_CTL_REQUEST:
                    value |= I915_DBUF_CTL_STATE
                else:
                    value &= ~I915_DBUF_CTL_STATE
                put_u32(self.bar, reg, value)

    def _i915_pll_lock_write(self, off, data):
        end = off + len(data)
        for reg in I915_PLL_LOCK_REGS:
            if off <= reg and reg + 4 <= end:
                value = struct.unpack_from("<I", data, reg - off)[0]
                if value & I915_PLL_ENABLE_BIT:
                    value |= I915_PLL_LOCK_BIT
                else:
                    value &= ~I915_PLL_LOCK_BIT
                if value & I915_PLL_FREQ_REQ_BIT:
                    value |= I915_PLL_FREQ_REQ_ACK_BIT
                else:
                    value &= ~I915_PLL_FREQ_REQ_ACK_BIT
                put_u32(self.bar, reg, value)

    def _i915_pcu_write(self, off, data):
        end = off + len(data)
        if off <= I915_PCU_MAILBOX and I915_PCU_MAILBOX + 4 <= end:
            value = struct.unpack_from("<I", data, I915_PCU_MAILBOX - off)[0]
            if value & I915_PCU_READY:
                self._i915_pcu_dispatch(value)
                # Clear READY (= command complete) and the error byte (= success).
                ack = value & ~(I915_PCU_READY | I915_PCU_ERROR_MASK)
                put_u32(self.bar, I915_PCU_MAILBOX, ack)

    def _i915_pcu_dispatch(self, mbox):
        # Layout per i915 GEN6_PCODE_MAILBOX: bits[7:0]=command, [15:8]=param1,
        # [23:16]=param2.  For MEM_SUBSYSYSTEM_INFO (0xd), param1 selects which
        # info structure Linux is reading.
        command = mbox & 0xFF
        param1 = (mbox >> 8) & 0xFF
        param2 = (mbox >> 16) & 0xFF
        if command == 0x0D:
            if param1 == 0x00:
                # GLOBAL_INFO: bits[3:0]=DRAM type (0=DDR4 on gen12),
                # [7:4]=num_channels, [11:8]=num_qgv_points, [13:12]=num_psf.
                # Report 2 channels of DDR4 with 1 QGV point — enough for
                # icl_find_qgv_points to pick a point.
                put_u32(self.bar, I915_PCU_DATA, (1 << 8) | (2 << 4) | 0)
            elif param1 == 0x01:
                # QGV_POINT_INFO(point): dclk in val[15:0] (× 16667/1000 → kHz),
                # t_rp[23:16], t_rcd[31:24]; val2 has t_rdpre[7:0], t_ras[15:8].
                # dclk=96 → ≈1.6 GHz, deburst=16 → ~12.8 GB/s, far above the
                # ~260 MB/s the 1024×768 plane needs.
                put_u32(self.bar, I915_PCU_DATA, 0x14140060)
                put_u32(self.bar, I915_PCU_DATA1, 0x0000280A)
            elif param1 == 0x02:
                # PSF GV info: 8 bits per psf point in val.  Zero means no
                # active PSF points, which is fine since we report 0 above.
                put_u32(self.bar, I915_PCU_DATA, 0)
        elif command == 0x0E:
            # SAGV_DE_MEM_SS_CONFIG: skl_pcode_request polls until reply bits
            # match REP_QGV_SAFE|REP_PSF_SAFE (=0 in bits[3:0]).
            cur = get_u32(self.bar, I915_PCU_DATA)
            put_u32(self.bar, I915_PCU_DATA, cur & ~0xF)
        # SKL_PCODE_CDCLK_CONTROL (0x07) and other write-style commands leave
        # DATA untouched so skl_pcode_request's "request == reply" check holds.

    def _i915_aux_write(self, off, data):
        end = off + len(data)
        for ctl_off, data_off in I915_DP_AUX_CTL_REGS.items():
            if off <= ctl_off and ctl_off + 4 <= end:
                value = struct.unpack_from("<I", data, ctl_off - off)[0]
                if value & DP_AUX_CH_CTL_SEND_BUSY:
                    self._i915_aux_start(ctl_off, data_off, value)
                else:
                    current = get_u32(self.bar, ctl_off)
                    clear = (
                        DP_AUX_CH_CTL_DONE
                        | DP_AUX_CH_CTL_TIME_OUT_ERROR
                        | DP_AUX_CH_CTL_RECEIVE_ERROR
                    )
                    put_u32(self.bar, ctl_off, current & ~(value & clear))

    def _i915_aux_start(self, ctl_off, data_off, ctl_value):
        send_len = (ctl_value & DP_AUX_CH_CTL_MESSAGE_SIZE_MASK) >> DP_AUX_CH_CTL_MESSAGE_SIZE_SHIFT
        tx = self._i915_aux_read_tx(data_off, send_len)
        rx = self._i915_aux_response(tx)
        self._i915_aux_write_rx(data_off, rx)
        status = DP_AUX_CH_CTL_DONE | (len(rx) << DP_AUX_CH_CTL_MESSAGE_SIZE_SHIFT)
        put_u32(self.bar, ctl_off, status)

    def _i915_aux_read_tx(self, data_off, count):
        raw = bytearray()
        for index in range(5):
            reg_off = data_off + index * 4
            if reg_off + 4 > len(self.bar):
                break
            raw.extend(struct.pack(">I", get_u32(self.bar, reg_off)))
        return bytes(raw[:count])

    def _i915_aux_write_rx(self, data_off, data):
        padded = data + bytes(max(0, 20 - len(data)))
        for index in range(5):
            chunk = padded[index * 4 : index * 4 + 4]
            if len(chunk) < 4:
                chunk += bytes(4 - len(chunk))
            reg_off = data_off + index * 4
            if reg_off + 4 <= len(self.bar):
                put_u32(self.bar, reg_off, struct.unpack(">I", chunk)[0])

    def _i915_aux_response(self, tx):
        if len(tx) < 3:
            return b"\x00"
        request = tx[0] >> 4
        request_base = request & ~DP_AUX_I2C_MOT
        address = ((tx[0] & 0x0F) << 16) | (tx[1] << 8) | tx[2]
        size = tx[3] + 1 if len(tx) >= 4 else 0
        payload = tx[4 : 4 + size]

        if request_base == DP_AUX_NATIVE_READ:
            return b"\x00" + self._i915_dpcd_read(address, size)
        if request_base == DP_AUX_NATIVE_WRITE:
            return b"\x00"
        if request_base == DP_AUX_I2C_READ:
            return b"\x00" + self._i915_i2c_read(address, size)
        if request_base in (DP_AUX_I2C_WRITE, DP_AUX_I2C_WRITE_STATUS_UPDATE):
            self._i915_i2c_write(address, payload)
            return b"\x00"
        return b"\x00"

    def _i915_dpcd_read(self, address, size):
        values = bytearray(size)
        for index in range(size):
            off = address + index
            if off == DP_DPCD_REV:
                values[index] = 0x12
            elif off == 0x001:
                values[index] = 0x0A
            elif off == 0x002:
                values[index] = 0x84
            elif off == 0x003:
                values[index] = 0x01
            elif off == DP_SET_POWER:
                values[index] = 0x01
            elif off == DP_EDP_DPCD_REV:
                values[index] = 0x01
            else:
                values[index] = 0
        return bytes(values)

    def _i915_i2c_write(self, address, payload):
        if address == 0x30 and payload:
            self.i915_aux_edid_segment = payload[0]
        elif address == 0x50 and payload:
            self.i915_aux_edid_offset = payload[-1]

    def _i915_i2c_read(self, address, size):
        if address != 0x50:
            return bytes(size)
        start = self.i915_aux_edid_segment * 256 + self.i915_aux_edid_offset
        data = bytearray()
        for index in range(size):
            data.append(I915_FAKE_EDID[(start + index) % len(I915_FAKE_EDID)])
        self.i915_aux_edid_offset = (self.i915_aux_edid_offset + size) & 0xFF
        return bytes(data)

    def _close_dma_map(self, entry):
        view = entry.get("mmap")
        if view is not None:
            try:
                view.close()
            except OSError:
                pass

    def _close_dma_maps(self):
        for entry in self.dma_maps:
            self._close_dma_map(entry)
        self.dma_maps = []

    def _close_fds(self, fds):
        for fd in fds:
            try:
                os.close(fd)
            except OSError:
                pass

    def _passed(self):
        return self.saw_pixels and (self.saw_flush or not self.args.require_flush)

    def _finish(self):
        self._flush_trace_repeat()
        if self.args.i915_scanout_sniff:
            self._i915_try_scanout_sample("finish")
        if self.args.proof:
            with open(self.args.proof, "w", encoding="utf-8") as proof:
                proof.write(f"saw_flush={int(self.saw_flush)}\n")
                proof.write(f"saw_pixels={int(self.saw_pixels)}\n")
                proof.write(f"checksum=0x{self.last_checksum:08x}\n")
                proof.write(f"nonzero_samples={self.last_nonzero}\n")
                proof.write(f"flush_count={self.flush_count}\n")
                proof.write(f"bar0=0x{self.config_bar0:08x}\n")
        if self.args.ppm and self.saw_pixels:
            write_ppm(self.args.ppm, self.bar, self.width, self.height, self.stride)
        status = "PASS" if self._passed() else "FAIL"
        print(
            f"[vfio-fakegpu] {status} saw_flush={self.saw_flush} saw_pixels={self.saw_pixels} "
            f"checksum=0x{self.last_checksum:08x} samples={self.last_nonzero}",
            flush=True,
        )
        try:
            os.unlink(self.sock_path)
        except FileNotFoundError:
            pass


def parse_int(text):
    return int(text, 0)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--socket", required=True)
    parser.add_argument("--width", type=int, default=320)
    parser.add_argument("--height", type=int, default=200)
    parser.add_argument("--size", type=parse_int, default=16 * 1024 * 1024)
    parser.add_argument("--bar1-size", type=parse_int, default=0)
    parser.add_argument("--bar2-size", type=parse_int, default=0)
    parser.add_argument("--bar3-size", type=parse_int, default=0)
    parser.add_argument("--bar4-size", type=parse_int, default=0)
    parser.add_argument("--bar5-size", type=parse_int, default=0)
    parser.add_argument("--timeout", type=float, default=40.0)
    parser.add_argument("--proof")
    parser.add_argument("--ppm")
    parser.add_argument("--require-flush", action="store_true")
    parser.add_argument("--exit-on-pass", action="store_true")
    parser.add_argument("--vendor", type=parse_int, default=0x8086)
    parser.add_argument("--device", type=parse_int, default=0x4680)
    parser.add_argument("--max-message", type=int, default=2 * 1024 * 1024)
    parser.add_argument("--max-xfer", type=int, default=1024 * 1024)
    parser.add_argument("--max-fds", type=int, default=16)
    parser.add_argument("--trace-access", action="store_true")
    parser.add_argument("--trace-bar-all", action="store_true")
    parser.add_argument("--trace-limit", type=int, default=512)
    parser.add_argument("--pci-msi-cap", action="store_true")
    parser.add_argument("--irq-intx-count", type=parse_int, default=0)
    parser.add_argument("--irq-msi-count", type=parse_int, default=0)
    parser.add_argument("--i915-ack-forcewake", action="store_true")
    parser.add_argument("--i915-virtual-edp", action="store_true")
    parser.add_argument("--i915-scanout-sniff", action="store_true")
    parser.add_argument("--amdgpu-polaris-shim", action="store_true")
    parser.add_argument("--amdgpu-vram-mb", type=parse_int, default=16)
    parser.add_argument("--amdgpu-count-low-vram-pixels", action="store_true")
    parser.add_argument(
        "--amdgpu-dispatch-dump-dir",
        default=None,
        help="When set, every compute DISPATCH_DIRECT writes "
             "dispatch_NNN.json + shader_NNN.bin into this directory. "
             "Self-contained hand-off format for downstream ISA emulators.",
    )
    parser.add_argument(
        "--amdgpu-shader-peek-bytes",
        type=parse_int,
        default=64,
        help="How many bytes of shader to read (and dump) per dispatch.",
    )
    parser.add_argument("--probe-no-fb", action="store_true")
    args = parser.parse_args()

    return VfioUserFakeGpu(args).serve()


if __name__ == "__main__":
    raise SystemExit(main())
