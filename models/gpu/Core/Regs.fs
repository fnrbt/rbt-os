/// Register constants, ported 1:1 from scripts/fake_gpu_vfio_user.py.
module FakeGpu.Regs

// ---- FSGP fake protocol registers (BAR0 header; always initialised) ----
let MAGIC = 0x46534750u
let VERSION = 1u
let REG_MAGIC = 0x00
let REG_VERSION = 0x04
let REG_FB_BASE = 0x10
let REG_FB_SIZE = 0x18
let REG_WIDTH = 0x20
let REG_HEIGHT = 0x24
let REG_STRIDE = 0x28
let REG_FORMAT = 0x2C
let REG_CONTROL = 0x30
let REG_FLUSH_X = 0x40
let REG_FLUSH_Y = 0x44
let REG_FLUSH_W = 0x48
let REG_FLUSH_H = 0x4C
let REG_FLUSH_CMD = 0x50
let FB_OFFSET = 0x1000

// ---- PCI ----
let PCI_STATUS_CAP_LIST = 1 <<< 4
let PCI_CAP_ID_MSI = 0x05
let PCI_MSI_CAP_OFFSET = 0x80
let PCI_MSI_FLAGS_64BIT = 0x0080
let VFIO_PCI_CONFIG_REGION_INDEX = 7

// ---- i915 ----
/// Ordered as in the Python dict.
let I915_FORCEWAKE_REQ_ACK_GEN9 = [ 0xA188, 0x130044; 0xA278, 0x0D84; 0xA270, 0x0D88 ]
let I915_FORCEWAKE_REQ_ACK =
    [ 0xA188, 0x130044
      0xA278, 0x0D84
      0xA540, 0x0D50
      0xA548, 0x0D58
      0xA560, 0x0D70 ]
/// MTL primary GT/RENDER, then media GT/VDBOX0/VDBOX2/VEBOX0/GSC.
let I915_FORCEWAKE_REQ_ACK_MTL =
    [ 0xA188, 0x0DFC
      0xA278, 0x0D84
      0x38A188, 0x380DFC
      0x38A540, 0x380D50
      0x38A548, 0x380D58
      0x38A560, 0x380D70
      0x38A618, 0x380DF8 ]
let I915_RESET_CTL_REGS_GEN9 = [ 0x20D0; 0x220D0; 0x120D0; 0x1A0D0 ]
let I915_RESET_CTL_REGS = [ 0x20D0; 0x220D0; 0x1C00D0; 0x1D00D0; 0x1C80D0 ]
/// CCS0 and media GSC RING_RESET_CTL; the latter is not a GSI register.
let I915_RESET_CTL_REGS_MTL = I915_RESET_CTL_REGS @ [ 0x1A0D0; 0x11A0D0 ]
let GU_CNTL_PROTECTED = 0x10100C
/// Standalone media GT's replicated GT register window. Engine rings are
/// outside GSI: e.g. VCS0 is still at 0x1C0000.
let MTL_MEDIA_GSI = 0x380000
/// Reset values (ADL-S).  IMRs reset to all-masked; GUC_STATUS reports the
/// GuC MIA core held in reset (GS_MIA_IN_RESET) since no GuC firmware runs.
let I915_PROBE_DEFAULTS =
    [ 0x9138, 0x00000001u      // GEN11_GT_SLICE_ENABLE: one slice
      0x42000, 0x8FC00000u     // SKL_FUSE_STATUS: download done + PG0..5 distributed
      0x44404, 0xFFFFFFFFu     // DE_PIPE_IMR(A..D)
      0x44414, 0xFFFFFFFFu
      0x44424, 0xFFFFFFFFu
      0x44434, 0xFFFFFFFFu
      0x44444, 0xFFFFFFFFu     // DE_PORT_IMR
      0x44464, 0xFFFFFFFFu     // DE_MISC_IMR
      0x44474, 0xFFFFFFFFu     // DE_HPD_IMR
      0x444F4, 0xFFFFFFFFu     // GU_MISC_IMR
      0x444E4, 0xFFFFFFFFu     // PCU_IMR
      0xC4004, 0xFFFFFFFFu     // SDEIMR
      0xC000, 0x00000001u ]    // GUC_STATUS: GS_MIA_IN_RESET
let I915_GGC_CONFIG = 0x50
let I915_GGC_GGMS_8M = 0x00C0
let I915_GGC_MMIO = 0x108040
let I915_GGC_MMIO_VALUE = (1u <<< 6) ||| (1u <<< 7)
let I915_DSMBASE_MMIO = 0x1080C0
/// SDEISR (south display engine ISR) and SDE_TC_HOTPLUG_ICP(HPD_PORT_TC3).
let I915_SDEISR = 0xC4000
let I915_SDE_TC3_HOTPLUG = 1u <<< 26
/// DDI select value of port TC3 (enum port PORT_TC3 = PORT_F = 5).
let I915_DDI_SELECT_TC3 = 6u
/// GEN6_STOLEN_RESERVED (i915_reg.h): gen11+ 64-bit, base in 63:20,
/// size code 8:7 (GEN8_STOLEN_RESERVED_1M = 0), ENABLE bit 0.
let I915_STOLEN_RESERVED = 0x1082C0
/// BSM (Base of Data Stolen Memory), gen11+: INTEL_GEN11_BSM_DW0/DW1.
let I915_GEN11_BSM_DW0 = 0xC0
/// Legacy BDSM config register (also mirrored on real parts).
let I915_BDSM = 0x5C

/// GGC.GMS encoding (x86 early-quirks gen9_stolen_size): 0x00-0xEF = 32 MiB
/// units; 0xF0-0xFE = 4 MiB units starting at 4 MiB.
let gmsOfMb (mb: int) =
    if mb % 32 = 0 && mb / 32 < 0xF0 then mb / 32
    elif mb % 4 = 0 && mb >= 4 && mb <= 60 then 0xF0 + mb / 4 - 1
    else failwith ("--stolen-mb " + string mb + ": not a GMS size (multiple of 32, or 4..60 step 4)")
let I915_GGTT_BASE = 0x800000
let I915_GGTT_SIZE = 0x800000
let I915_GGTT_PTE_SIZE = 8
let I915_GGTT_PAGE_SIZE = 4096
let I915_GGTT_PTE_VALID = 1UL
let I915_GGTT_PTE_ADDR_MASK = 0x00003FFFFFFFF000UL
let I915_GGTT_PTE_LM = 1UL <<< 1

let private ascii (s: string) = System.Text.Encoding.ASCII.GetBytes s
let I915_FB_WRITE_SIGNATURE = ascii "FSC-I915-FB0-PROBE-20260511\n"
let I915_FB_WRITE_SECONDARY_SIGNATURE = ascii "FSC-I915-FB0-PAGE1-20260511\n"
let I915_FB_WRITE_SECONDARY_OFFSET = I915_GGTT_PAGE_SIZE
let I915_KMS_PROBE_SIGNATURE = ascii "FSC-I915-KMS-PROBE-20260511\n"
let I915_KMS_PROBE_SECONDARY = ascii "FSC-I915-KMS-PAGE1-20260511\n"
let I915_FB_SIGNATURES =
    [ I915_FB_WRITE_SIGNATURE, I915_FB_WRITE_SECONDARY_SIGNATURE, "fb0"
      I915_KMS_PROBE_SIGNATURE, I915_KMS_PROBE_SECONDARY, "kms" ]

let I915_PLANE_CTL_ENABLE = 1u <<< 31
let I915_PLANE_CTL_TILED_MASK = 0x00001C00u
let I915_PLANE_CTL_TILED_LINEAR = 0x0u <<< 10
let I915_PLANE_CTL_TILED_X = 0x1u <<< 10
let I915_PLANE_CTL_TILED_Y = 0x4u <<< 10
let I915_PLANE_CTL_TILED_YF = 0x5u <<< 10
let strideUnitForTile (t: uint32) =
    if t = I915_PLANE_CTL_TILED_LINEAR then 64
    elif t = I915_PLANE_CTL_TILED_X then 512
    elif t = I915_PLANE_CTL_TILED_Y then 128
    elif t = I915_PLANE_CTL_TILED_YF then 128
    else 64
let tileName (t: uint32) =
    if t = I915_PLANE_CTL_TILED_LINEAR then "linear"
    elif t = I915_PLANE_CTL_TILED_X then "X-tile"
    elif t = I915_PLANE_CTL_TILED_Y then "Y-tile"
    elif t = I915_PLANE_CTL_TILED_YF then "Yf/tile4"
    else $"unknown(0x{t:x})"
let I915_PLANE_CTL_FORMAT_MASK = 0x0F800000u   // ICL+: bits 27:23
let I915_PLANE_CTL_ASYNC_FLIP = 1u <<< 9
let I915_PLANE_SURFLIVE (pipe: int) (plane: int) = 0x701AC + pipe * 0x1000 + plane * 0x100
let I915_PLANE_STRIDE_MASK = 0x00000FFFu
let I915_PLANE_SURF_ADDR_MASK = 0xFFFFF000u

let I915_DSB_BASE = 0x70B00
let I915_DSB_PIPE_STRIDE = 0x1000
let I915_DSB_ID_STRIDE = 0x100
let I915_DSB_ID_COUNT = 3
let I915_DSB_HEAD_OFF = 0x0
let I915_DSB_TAIL_OFF = 0x4
let I915_DSB_CTRL_OFF = 0x8
let I915_DSB_INTERRUPT_OFF = 0x28
let I915_DSB_CURRENT_HEAD_OFF = 0x2C
let I915_DSB_OPCODE_SHIFT = 24
let I915_DSB_OPCODE_NOOP = 0x0u
let I915_DSB_OPCODE_MMIO_WRITE = 0x1u
let I915_DSB_OPCODE_INDEXED_WRITE = 0x9u
let I915_DSB_OPCODE_GOSUB = 0xCu
let I915_DSB_REG_VALUE_MASK = 0x000FFFFFu
let I915_DSB_GOSUB_HEAD_SHIFT = 26
let I915_DSB_GOSUB_TAIL_MASK = (1UL <<< I915_DSB_GOSUB_HEAD_SHIFT) - 1UL

/// Power-well control families: each has BIOS/DRIVER/KVMR/DEBUG copies; a
/// well's STATE bit (2i) is the OR of the REQ bits (2i+1) over the copies.
let I915_POWER_WELL_FAMILIES =
    [ [ 0x45400; 0x45404; 0x45408; 0x4540C ]   // HSW_PWR_WELL_CTL1..4 (PW1..PW5)
      [ 0x45440; 0x45444; 0x45448; 0x4544C ]   // ICL_PWR_WELL_CTL_AUX1..4
      [ 0x45450; 0x45454; 0x45458; 0x4545C ] ] // ICL_PWR_WELL_CTL_DDI1..4
/// ADL-S has two DBUF slices (DBUF_CTL_S1/S2).
let I915_DBUF_CTL_REGS = [ 0x45008; 0x44FE8 ]
/// ADL-P (display 13) has four: DBUF_CTL_S2/S3 too (skl_watermark_regs.h).
let I915_ADLP_DBUF_CTL_EXTRA = [ 0x44300; 0x44304 ]
/// ADL-P PLLs besides DPLL0/1: TBT_PLL_ENABLE and the four Type-C (Dekel)
/// PLLs, ADLP_PORTTC_PLL_ENABLE(tc) = 0x46038 + 8 * tc (intel_tc_pll_enable_reg).
/// SKL_FUSE_STATUS on ADL-P: also PG6..PG9 (PW_A..PW_D, hsw.idx 5..8 ->
/// pw_idx_to_pg = idx + 1, bit 27 - pg).
let I915_ADLP_FUSE_STATUS = 0x8FFC0000u
let I915_DBUF_CTL_REQUEST = 1u <<< 31
let I915_DBUF_CTL_STATE = 1u <<< 30
let I915_PCU_MAILBOX = 0x138124
let I915_PCU_DATA = 0x138128
let I915_PCU_DATA1 = 0x13812C
let I915_PCU_READY = 1u <<< 31
let I915_PCU_ERROR_MASK = 0xFFu
/// ADL-S DPLL0..3 (ICL_DPLL_ENABLE) + the CDCLK PLL (BXT_DE_PLL_ENABLE).
let I915_PLL_LOCK_REGS = [ 0x46010; 0x46014; 0x46018; 0x46030; 0x46070 ]
let SKL_DSSM = 0x51004
let I915_CDCLK_PLL_ENABLE = 0x46070
let I915_PLL_ENABLE_BIT = 1u <<< 31
let I915_PLL_LOCK_BIT = 1u <<< 30
let I915_PLL_POWER_ENABLE_BIT = 1u <<< 27
let I915_PLL_POWER_STATE_BIT = 1u <<< 26
let I915_PLL_FREQ_REQ_BIT = 1u <<< 23
let I915_PLL_FREQ_REQ_ACK_BIT = 1u <<< 22
/// ADL-S DDI ports: A and TC1..TC4 (enum port D..G).
let I915_DDI_BUF_CTL_REGS = [ 0x64000; 0x64300; 0x64400; 0x64500; 0x64600 ]
let I915_DDI_BUF_CTL_ENABLE_BIT = 1u <<< 31
let I915_DDI_BUF_CTL_IS_IDLE_BIT = 1u <<< 7
/// TGL+: DP_TP_CTL/STATUS live per transcoder.
let I915_DP_TP_PAIRS =
    [ 0x60540, 0x60544
      0x61540, 0x61544
      0x62540, 0x62544
      0x63540, 0x63544 ]
let I915_DP_TP_CTL_LINK_TRAIN_MASK = 0x7u <<< 8
let I915_DP_TP_CTL_LINK_TRAIN_IDLE = 2u <<< 8
let I915_DP_TP_STATUS_IDLE_DONE_BIT = 1u <<< 25
let I915_PP_PAIRS = [ 0xC7204, 0xC7200; 0xC7304, 0xC7300 ]
let I915_PP_CONTROL_POWER_TARGET_BIT = 1u
let I915_PP_STATUS_PP_ON_BIT = 1u <<< 31
let I915_PP_STATUS_SEQUENCE_NONE = 0u
let I915_PP_STATUS_STATE_ON_IDLE = 0x8u
let I915_PP_STATUS_STATE_OFF_IDLE = 0x0u
let I915_TRANSCONF_REGS = [ 0x70008, 0; 0x71008, 1; 0x72008, 2; 0x73008, 3 ]
/// SKL/KBL's dedicated eDP transcoder occupies timing bank 0x6F000.
let I915_EDP_TRANS_BANK = 15
let I915_EDP_TRANSCONF = 0x7F008
let I915_TRANSCONF_ENABLE_BIT = 1u <<< 31
let I915_TRANSCONF_STATE_BIT = 1u <<< 30
// Gen8-10: master at 0x44200, GT0 bits 15:0 RCS, 31:16 BCS.
let I915_GEN8_GT_IMR = 0x44304
let I915_GEN8_GT_IIR = 0x44308
let I915_GEN8_GT_IER = 0x4430C
let I915_GEN11_GFX_MSTR_IRQ = 0x190010
let I915_GEN11_MASTER_IRQ_BIT = 1u <<< 31
let I915_GEN11_DISPLAY_IRQ_BIT = 1u <<< 16
let I915_GEN11_DISPLAY_INT_CTL = 0x44200
let I915_GEN11_DE_PIPE_BIT (pipe: int) = 1u <<< (16 + pipe)
let I915_GEN8_DE_PIPE_IIR (pipe: int) = 0x44408 + 0x10 * pipe
let I915_GEN8_DE_PIPE_IMR (pipe: int) = 0x44404 + 0x10 * pipe
let I915_GEN8_DE_PIPE_IER (pipe: int) = 0x4440C + 0x10 * pipe
let I915_GEN8_PIPE_VBLANK = 1u
let I915_GEN9_PLANE_FLIP_DONE (plane: int) = 1u <<< (3 + plane)
let I915_W1C_REGS = [ for p in 0..3 -> I915_GEN8_DE_PIPE_IIR p ]
let I915_VBLANK_HZ = 100.0
let I915_VBLANK_FRAME_STEP = 1u
let I915_PIPEDSL (pipe: int) = 0x70000 + 0x1000 * pipe
let I915_PIPEFRAMEPIXEL (pipe: int) = 0x70044 + 0x1000 * pipe
let I915_PIPEFRAME (pipe: int) = 0x70040 + 0x1000 * pipe
let I915_FAKE_VBLANK_SCANLINE = 778u
let I915_GEN11_MSTR_STATUS_MASK = 0xFFFF0000u &&& ~~~I915_GEN11_MASTER_IRQ_BIT
let I915_GEN11_DE_INT_CTL_PIPES_MASK = 0xFu <<< 16
let I915_GEN11_DE_INT_CTL_ENABLE_BIT = 1u <<< 31

/// AUX channels matching the ADL-S ports: A and USBC1..4 (D..G).
let I915_DP_AUX_CTL_REGS =
    [ 0x64010, 0x64014
      0x64310, 0x64314
      0x64410, 0x64414
      0x64510, 0x64514
      0x64610, 0x64614 ]
let DP_AUX_CH_CTL_SEND_BUSY = 1u <<< 31
let DP_AUX_CH_CTL_DONE = 1u <<< 30
let DP_AUX_CH_CTL_TIME_OUT_ERROR = 1u <<< 28
let DP_AUX_CH_CTL_RECEIVE_ERROR = 1u <<< 25
let DP_AUX_CH_CTL_MESSAGE_SIZE_MASK = 0x1Fu <<< 20
let DP_AUX_CH_CTL_MESSAGE_SIZE_SHIFT = 20
let DP_AUX_NATIVE_WRITE = 0x8
let DP_AUX_NATIVE_READ = 0x9
let DP_AUX_I2C_WRITE = 0x0
let DP_AUX_I2C_READ = 0x1
let DP_AUX_I2C_WRITE_STATUS_UPDATE = 0x2
let DP_AUX_I2C_MOT = 0x4
let DP_DPCD_REV = 0x000
let DP_SET_POWER = 0x600
let DP_EDP_DPCD_REV = 0x700

let I915_FAKE_EDID : byte[] =
    [| 0x00uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0x00uy
       0x31uy; 0xD8uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
       0x05uy; 0x16uy; 0x01uy; 0x03uy; 0x80uy; 0x10uy; 0x09uy; 0x78uy
       0x0Auy; 0xEEuy; 0x91uy; 0xA3uy; 0x54uy; 0x4Cuy; 0x99uy; 0x26uy
       0x0Fuy; 0x50uy; 0x54uy; 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x01uy
       0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy
       0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x64uy; 0x19uy
       0x00uy; 0x40uy; 0x41uy; 0x00uy; 0x26uy; 0x30uy; 0x18uy; 0x88uy
       0x36uy; 0x00uy; 0xA0uy; 0x5Auy; 0x00uy; 0x00uy; 0x00uy; 0x18uy
       0x00uy; 0x00uy; 0x00uy; 0xFCuy; 0x00uy; 0x46uy; 0x53uy; 0x43uy
       0x20uy; 0x49uy; 0x6Euy; 0x74uy; 0x65uy; 0x6Cuy; 0x0Auy; 0x20uy
       0x20uy; 0x00uy; 0x00uy; 0x00uy; 0xFDuy; 0x00uy; 0x3Buy; 0x3Duy
       0x1Euy; 0x46uy; 0x0Fuy; 0x00uy; 0x0Auy; 0x20uy; 0x20uy; 0x20uy
       0x20uy; 0x20uy; 0x20uy; 0x00uy; 0x00uy; 0x00uy; 0x10uy; 0x00uy
       0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
       0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x43uy |]

/// Python I915_PLANE_REG_BASES (dict insertion order).
let I915_PLANE_REG_BASES =
    [ "ctl", 0x70180
      "stride", 0x70188
      "pos", 0x7018C
      "size", 0x70190
      "surf", 0x7019C
      "offset", 0x701A4 ]

/// (regOff, pipe, plane, name) in Python dict insertion order.
let I915_PLANE_REGS =
    [| for pipe in 0..3 do
         for plane in 0..6 do   // planes 1..7 (ADL-S has 5, ADL-P 7)
           for (name, b) in I915_PLANE_REG_BASES do
             yield (b + pipe * 0x1000 + plane * 0x100, pipe, plane, name) |]

/// (regOff, pipe, dsbId, name) in Python dict insertion order.
let I915_DSB_REGS =
    [| for pipe in 0..3 do
         for id in 0 .. I915_DSB_ID_COUNT - 1 do
           let b = I915_DSB_BASE + pipe * I915_DSB_PIPE_STRIDE + id * I915_DSB_ID_STRIDE
           yield (b + I915_DSB_HEAD_OFF, pipe, id, "head")
           yield (b + I915_DSB_TAIL_OFF, pipe, id, "tail")
           yield (b + I915_DSB_CTRL_OFF, pipe, id, "ctrl") |]

/// Bounding box of all plane/DSB registers, for a cheap pre-filter.
let PLANE_DSB_LO =
    min (I915_PLANE_REGS |> Array.map (fun (o, _, _, _) -> o) |> Array.min)
        (I915_DSB_REGS |> Array.map (fun (o, _, _, _) -> o) |> Array.min)
let PLANE_DSB_HI =
    4 + max (I915_PLANE_REGS |> Array.map (fun (o, _, _, _) -> o) |> Array.max)
            (I915_DSB_REGS |> Array.map (fun (o, _, _, _) -> o) |> Array.max)

let pipeName (pipe: int) = string (char (int 'A' + pipe))

// ---- Interrupt units (GEN8+ ISR/IMR/IIR/IER blocks) ----
let I915_DE_PIPE_ISR (pipe: int) = 0x44400 + 0x10 * pipe
let I915_DE_PORT_IIR = 0x44448
let I915_DE_PORT_IER = 0x4444C
let I915_DE_MISC_IIR = 0x44468
let I915_DE_MISC_IER = 0x4446C
let I915_DE_HPD_IIR = 0x44478
let I915_DE_HPD_IER = 0x4447C
/// Every interrupt-identity register Linux resets/acks: all write-1-to-clear.
let I915_W1C_IIRS =
    set [ yield! I915_W1C_REGS
          yield I915_DE_PORT_IIR
          yield I915_DE_MISC_IIR
          yield I915_DE_HPD_IIR
          yield 0x444F8            // GEN11_GU_MISC_IIR
          yield 0x444E8            // GEN8_PCU_IIR
          yield 0xC4008            // SDEIIR
          for t in 0..3 -> 0x60818 + 0x1000 * t ]  // TRANS_PSR_IIR
let I915_GEN12_DSB_INT (id: int) = 1u <<< (13 + id)
let I915_DSB_CTRL_ENABLE = 1u <<< 31
let I915_DSB_CTRL_WAIT_FOR_VBLANK = 1u <<< 28
let I915_DSB_CTRL_HALT = 1u <<< 16
let I915_DSB_CTRL_BUSY = 1u
let I915_DSB_POLLFUNC_OFF = 0x10
let I915_DSB_POLLMASK_OFF = 0x1C
let I915_DSB_INT_PROG_EN = 1u <<< 16
let I915_DSB_INT_PROG_STATUS = 1u
let I915_DSB_INT_GTT_FAULT_STATUS = 1u <<< 3
let I915_DSB_INT_POLL_ERR_STATUS = 1u <<< 1
/// Display 12/13: status bits 3:0 are W1C; non-existent ones are plain R/W.
let I915_DSB_INT_STATUS_W1C = 0xFu
let I915_DSB_OPCODE_WAIT_USEC = 0x2u
let I915_DSB_OPCODE_WAIT_SCANLINE = 0x3u
let I915_DSB_OPCODE_WAIT_VBLANKS = 0x4u
let I915_DSB_OPCODE_WAIT_DSL_IN = 0x5u
let I915_DSB_OPCODE_WAIT_DSL_OUT = 0x6u
let I915_DSB_OPCODE_INTERRUPT = 0x7u
let I915_DSB_OPCODE_POLL = 0xAu
let I915_DSB_BYTE_EN_SHIFT = 20

// ---- Transcoder timing / link M/N (trans == pipe on ADL-S) ----
let I915_TRANS_HTOTAL (t: int) = 0x60000 + 0x1000 * t
let I915_TRANS_VTOTAL (t: int) = 0x6000C + 0x1000 * t
let I915_TRANS_VBLANK (t: int) = 0x60010 + 0x1000 * t
let I915_TRANS_LINKM1 (t: int) = 0x60040 + 0x1000 * t
let I915_TRANS_LINKN1 (t: int) = 0x60044 + 0x1000 * t
let I915_TRANS_DDI_FUNC_CTL (t: int) = 0x60400 + 0x1000 * t
let I915_PIPE_FRMCOUNT (pipe: int) = 0x70040 + 0x1000 * pipe
let I915_PIPE_FLIPCOUNT (pipe: int) = 0x70044 + 0x1000 * pipe
let I915_FALLBACK_REFRESH_HZ = 60.0
