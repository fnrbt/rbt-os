[<AutoOpen>]
module IntelRegs

// ============================================================================
// Intel display / GT register definitions shared by
//   * the fsc OS driver (drivers/graphics/intel/gpu_intel.fs, compiled by fsc), and
//   * the .NET emulated Intel GPU (compiled with models/gpu/regs/HostPrelude.fs).
//
// Target: Gen12 display (Xe_D / Alder Lake-S, PCI 8086:4680).  Gen9 (Skylake,
// Kaby Lake, Coffee Lake) differences are noted in comments marked "Gen9:".
// Source of truth: Linux i915 headers (display/intel_display_regs.h,
// display/skl_universal_plane_regs.h, display/skl_watermark_regs.h,
// display/intel_dp_aux_regs.h, display/intel_pps_regs.h, display/intel_dsb_regs.h,
// gt/intel_gt_regs.h, gt/intel_gtt.h, gt/intel_engine_regs.h, i915_reg.h,
// include/drm/intel/{intel_gmd_interrupt_regs.h, intel_pcode_regs.h,
// pci_config.h, i915_drm.h}).
//
// All MMIO offsets are relative to BAR0 (GTTMMADR).
//
// ---- Rules for this file (it must compile under fsc AND .NET) -------------
//  * Only constants, tiny arithmetic functions and [<Struct; RawOverlay>] register types.
//    fsc's code generator is fragile with large function bodies.
//  * No literal >= 0x80000000: in .NET `int` that is negative, and fsc would
//    sign-extend it to 64 bits, so it would never compare equal to a
//    zero-extended ptrRead32.  Bit 31 is exposed via the struct fields
//    (e.g. PlaneCtl.enable) or as a bit NUMBER constant (e.g. xxxBit = 31).
//  * Units: "pipe" 0..3 = A..D, "trans" 0..3 = transcoder A..D,
//    "plane" 0.. = PLANE_1 (primary) .. , "port" 0.. = DDI A.. (enum port).
//
// ---- Bitfield structs ------------------------------------------------------
// fsc packs [<Bits N>] fields LSB-first, in declaration order, into 32-bit
// containers (see Lower.fs lowerEntity "Struct record").  A field that would
// overflow bit 31 starts a new 4-byte container.  Every register struct below
// declares contiguous fields (with explicit rsvdN fillers) summing to exactly
// 32 bits per dword, so field order == hardware bit order, low bit first.
// RawOverlay also marks these layouts as memory views in standard F# builds.
// Usage from the OS:
//     let mutable pc = structAt<PlaneCtl> (bar0 + regPlaneCtl 0 0)
//     pc.enable <- 1           // read-modify-write of bit 31 only
// Every field write is a separate 32-bit RMW; to program a whole register
// atomically, build the value and use ptrWrite32 directly.
// models/gpu/regs/RegsCheck verifies every struct against the Linux masks.
// ============================================================================

// ----------------------------------------------------------------------------
// PCI identity / config space
// ----------------------------------------------------------------------------
let intelPciVendor = 0x8086
let intelPciDevAdlS = 0x4680            // Alder Lake-S GT1 (32EU)

// GGC / GMCH_CTRL: PCI config 0x50 (16-bit).  Gen12 also mirrors it at MMIO
// 0x108040 (32-bit, upper half reserved).  Linux: SNB_GMCH_CTRL / GGC.
let cfgGgc = 0x50
let regGgc = 0x108040
// BDSM (base of data stolen memory): Gen9 PCI cfg 0x5C (32-bit, bits 31:20);
// Gen11+ 64-bit at cfg 0xC0/0xC4 and MMIO mirror GEN6_DSMBASE 0x1080C0.
let cfgBsmGen9 = 0x5C
let cfgBsmLoGen11 = 0xC0
let cfgBsmHiGen11 = 0xC4
let regDsmBase = 0x1080C0               // 64-bit: lo dword 0x1080C0, hi 0x1080C4
let regGsmBase = 0x108100               // GEN6_GSMBASE (GTT stolen base)

// GGC layout (identical Gen8..Gen12; Gen6/7 used GGMS 9:8, GMS 7:3).
// bit 0 GGCLCK and bit 1 IVD (VGA disable) are from the Intel datasheet;
// Linux only defines GMS_MASK 15:8 and GGMS_MASK 7:6.
[<Struct; RawOverlay>]
type Ggc = {
    [<Bits 1>]  mutable lock: int        // [0]     GGC lock
    [<Bits 1>]  mutable ivd: int         // [1]     IGD VGA disable
    [<Bits 4>]  mutable rsvd0: int       // [5:2]
    [<Bits 2>]  mutable ggms: int        // [7:6]   GTT size: 1 << ggms MiB (3 = 8 MiB)
    [<Bits 8>]  mutable gms: int         // [15:8]  stolen: <0xF0: gms*32MiB, >=0xF0: (gms-0xEF)*4MiB
    [<Bits 16>] mutable rsvd1: int       // [31:16]
}
let ggcGgms8M = 3

// GEN6_DSMBASE (64-bit): base in bits 63:20 (Gen11+), 31:20 (Gen6-9 BDSM).
[<Struct; RawOverlay>]
type DsmBase = {
    [<Bits 1>]  mutable lock: int        // [0]
    [<Bits 19>] mutable rsvd0: int       // [19:1]
    [<Bits 12>] mutable baseLo: int      // [31:20] base bits 31:20
    [<Bits 32>] mutable baseHi: int      // [63:32] base bits 63:32 (Gen11+)
}

// ----------------------------------------------------------------------------
// GGTT: lives at GTTMMADR + 8 MiB (GTTMMADR is 16 MiB on Gen9 and Gen12).
// One 64-bit PTE per 4 KiB page; 8 MiB of PTEs => 4 GiB of GGTT space.
// ----------------------------------------------------------------------------
let ggttOffset = 0x800000
let ggttSize = 0x800000
let ggttPteSize = 8
let ggttPageSize = 4096
let ggttPteAddr (gfxAddr: int) = ggttOffset + (gfxAddr / ggttPageSize) * ggttPteSize

// Gen12 GGTT PTE.  Gen9: address is bits 38:12 (GEN8 PTE), no LM bit.
// GEN12_GGTT_PTE_ADDR_MASK = GENMASK_ULL(45, 12); LM (bit 1) = discrete LMEM.
[<Struct; RawOverlay>]
type GgttPte = {
    [<Bits 1>]  mutable present: int     // [0]     GEN8_PAGE_PRESENT
    [<Bits 1>]  mutable lm: int          // [1]     GEN12_GGTT_PTE_LM (Gen9: GEN8_PAGE_RW, ignored in GGTT)
    [<Bits 10>] mutable rsvd0: int       // [11:2]
    [<Bits 20>] mutable addrLo: int      // [31:12] phys addr bits 31:12
    [<Bits 14>] mutable addrHi: int      // [45:32] phys addr bits 45:32
    [<Bits 6>]  mutable rsvd1: int       // [51:46]
    [<Bits 2>]  mutable pat: int         // [53:52] MTL_GGTT_PTE_PAT0/1 (MTL+ only)
    [<Bits 10>] mutable rsvd2: int       // [63:54]
}

// ----------------------------------------------------------------------------
// Forcewake (Gen9+ multi-domain).  Request registers are "masked" registers:
// bits 31:16 select which of bits 15:0 the write affects.
// ----------------------------------------------------------------------------
let regForcewakeGt = 0xA188             // FORCEWAKE_GT_GEN9
let regForcewakeAckGt = 0x130044        // FORCEWAKE_ACK_GT_GEN9
let regForcewakeRender = 0xA278         // FORCEWAKE_RENDER_GEN9
let regForcewakeAckRender = 0x0D84      // FORCEWAKE_ACK_RENDER_GEN9
let regForcewakeMedia = 0xA270          // FORCEWAKE_MEDIA_GEN9 (Gen9/10 only)
let regForcewakeAckMedia = 0x0D88       // FORCEWAKE_ACK_MEDIA_GEN9
let regForcewakeVdbox (n: int) = 0xA540 + n * 4      // Gen11+
let regForcewakeAckVdbox (n: int) = 0x0D50 + n * 4
let regForcewakeVebox (n: int) = 0xA560 + n * 4      // Gen11+
let regForcewakeAckVebox (n: int) = 0x0D70 + n * 4
let forcewakeKernel = 0x1                // FORCEWAKE_KERNEL  (bit 0)
let forcewakeUser = 0x2                  // FORCEWAKE_USER    (bit 1)
let forcewakeKernelFallback = 0x8000     // FORCEWAKE_KERNEL_FALLBACK (bit 15)
// masked-register value helpers: set/clear bits `b` (b within 15:0)
let maskedBitEnable (b: int) = (b <<< 16) ||| b
let maskedBitDisable (b: int) = b <<< 16

[<Struct; RawOverlay>]
type MaskedReg = {
    [<Bits 16>] mutable value: int       // [15:0]
    [<Bits 16>] mutable mask: int        // [31:16] write-enable for bits 15:0
}

[<Struct; RawOverlay>]
type ForcewakeAck = {
    [<Bits 1>]  mutable kernel: int      // [0]
    [<Bits 1>]  mutable user: int        // [1]
    [<Bits 13>] mutable rsvd0: int       // [14:2]
    [<Bits 1>]  mutable kernelFallback: int // [15]
    [<Bits 16>] mutable rsvd1: int       // [31:16]
}

// ----------------------------------------------------------------------------
// GT reset / fuses / misc probe registers
// ----------------------------------------------------------------------------
let regGdrst = 0x941C                   // GEN6_GDRST, write bit, poll until clear
let gdrstFull = 0x1                     // GEN6_GRDOM_FULL (bit 0)
let regGtSliceEnable = 0x9138           // GEN11_GT_SLICE_ENABLE
let regGtGeometryDssEnable = 0x913C     // GEN12_GT_GEOMETRY_DSS_ENABLE
let regMirrorFuse3 = 0x9118             // GEN10_MIRROR_FUSE3
// Engine MMIO bases; RING_RESET_CTL(base) = base + 0xD0 (masked register)
let engineBaseRcs = 0x2000
let engineBaseBcs = 0x22000
let engineBaseVcs0 = 0x1C0000
let engineBaseVcs2 = 0x1D0000
let engineBaseVecs0 = 0x1C8000
let regRingResetCtl (engineBase: int) = engineBase + 0xD0

[<Struct; RawOverlay>]
type RingResetCtl = {
    [<Bits 1>]  mutable requestReset: int // [0]  RESET_CTL_REQUEST_RESET
    [<Bits 1>]  mutable readyToReset: int // [1]  RESET_CTL_READY_TO_RESET
    [<Bits 1>]  mutable catError: int    // [2]  RESET_CTL_CAT_ERROR
    [<Bits 13>] mutable rsvd0: int       // [15:3]
    [<Bits 16>] mutable mask: int        // [31:16] masked-write enables
}

// SKL_FUSE_STATUS: PG_DIST_STATUS(pg) = bit (27 - pg)
let regFuseStatus = 0x42000
[<Struct; RawOverlay>]
type FuseStatus = {
    [<Bits 22>] mutable rsvd0: int       // [21:0]
    [<Bits 1>]  mutable pg5Dist: int     // [22]
    [<Bits 1>]  mutable pg4Dist: int     // [23]
    [<Bits 1>]  mutable pg3Dist: int     // [24]
    [<Bits 1>]  mutable pg2Dist: int     // [25]
    [<Bits 1>]  mutable pg1Dist: int     // [26]
    [<Bits 1>]  mutable pg0Dist: int     // [27]
    [<Bits 3>]  mutable rsvd1: int       // [30:28]
    [<Bits 1>]  mutable downloadDone: int // [31] SKL_FUSE_DOWNLOAD_STATUS
}

// PCU (pcode) mailbox: write DATA0/DATA1, then MAILBOX with ready=1, poll
// until ready=0; error code returned in bits 7:0.
let regPcodeMailbox = 0x138124          // GEN6_PCODE_MAILBOX
let regPcodeData0 = 0x138128            // GEN6_PCODE_DATA0
let regPcodeData1 = 0x13812C            // GEN6_PCODE_DATA1
let pcodeSklCdclkControl = 0x07
let pcodeMemSubsystemInfo = 0x0D        // ICL_PCODE_MEM_SUBSYSYSTEM_INFO
let pcodeSagvDeMemSsConfig = 0x0E       // ICL_PCODE_SAGV_DE_MEM_SS_CONFIG
let pcodeMemSsReadGlobalInfo = 0        // param1 = 0
let pcodeMemSsReadQgvPointInfo = 1      // param1 = 1, param2 = point
[<Struct; RawOverlay>]
type PcodeMailbox = {
    [<Bits 8>]  mutable command: int     // [7:0]   command in, error code out
    [<Bits 8>]  mutable param1: int      // [15:8]
    [<Bits 8>]  mutable param2: int      // [23:16]
    [<Bits 7>]  mutable rsvd0: int       // [30:24]
    [<Bits 1>]  mutable ready: int       // [31]    GEN6_PCODE_READY (busy)
}

// ----------------------------------------------------------------------------
// Interrupts.
// Gen11+: GEN11_GFX_MSTR_IRQ (0x190010) -> GEN11_DISPLAY_INT_CTL (0x44200)
//         -> GEN8_DE_PIPE_IIR(pipe) etc.
// Gen9:   no 0x190010; 0x44200 is GEN8_MASTER_IRQ (see Gen8MasterIrq) and is
//         the single top-level master for GT + display.
// IIR registers are write-1-to-clear; IMR defaults to all ones (masked).
// ----------------------------------------------------------------------------
let regGfxMstrIrq = 0x190010
[<Struct; RawOverlay>]
type GfxMstrIrq = {
    [<Bits 1>]  mutable gtDw0: int       // [0]  GEN11_GT_DW0_IRQ
    [<Bits 1>]  mutable gtDw1: int       // [1]  GEN11_GT_DW1_IRQ
    [<Bits 14>] mutable rsvd0: int       // [15:2]
    [<Bits 1>]  mutable display: int     // [16] GEN11_DISPLAY_IRQ
    [<Bits 12>] mutable rsvd1: int       // [28:17]
    [<Bits 1>]  mutable guMisc: int      // [29] GEN11_GU_MISC_IRQ
    [<Bits 1>]  mutable pcu: int         // [30] GEN11_PCU_IRQ
    [<Bits 1>]  mutable master: int      // [31] GEN11_MASTER_IRQ (RW enable)
}

let regDisplayIntCtl = 0x44200          // GEN11_DISPLAY_INT_CTL (Gen9: GEN8_MASTER_IRQ)
[<Struct; RawOverlay>]
type DisplayIntCtl = {
    [<Bits 16>] mutable rsvd0: int       // [15:0]
    [<Bits 1>]  mutable dePipeA: int     // [16] GEN11_DE_PIPE_A
    [<Bits 1>]  mutable dePipeB: int     // [17]
    [<Bits 1>]  mutable dePipeC: int     // [18]
    [<Bits 1>]  mutable dePipeD: int     // [19] GEN8_DE_PIPE_IRQ(3)
    [<Bits 1>]  mutable dePort: int      // [20] GEN11_DE_PORT_IRQ
    [<Bits 1>]  mutable deHpd: int       // [21] GEN11_DE_HPD_IRQ
    [<Bits 1>]  mutable deMisc: int      // [22] GEN11_DE_MISC_IRQ
    [<Bits 1>]  mutable dePch: int       // [23] GEN11_DE_PCH_IRQ
    [<Bits 1>]  mutable audioCodec: int  // [24] GEN11_AUDIO_CODEC_IRQ
    [<Bits 6>]  mutable rsvd1: int       // [30:25]
    [<Bits 1>]  mutable enable: int      // [31] GEN11_DISPLAY_IRQ_ENABLE
}
let displayIntCtlPipeBit (pipe: int) = 16 + pipe   // bit number

// Gen9 only: GEN8_MASTER_IRQ at 0x44200
[<Struct; RawOverlay>]
type Gen8MasterIrq = {
    [<Bits 1>]  mutable gtRcs: int       // [0]
    [<Bits 1>]  mutable gtBcs: int       // [1]
    [<Bits 1>]  mutable gtVcs0: int      // [2]
    [<Bits 1>]  mutable gtVcs1: int      // [3]
    [<Bits 1>]  mutable gtPm: int        // [4]
    [<Bits 1>]  mutable gtGuc: int       // [5]
    [<Bits 1>]  mutable gtVecs: int      // [6]
    [<Bits 9>]  mutable rsvd0: int       // [15:7]
    [<Bits 1>]  mutable dePipeA: int     // [16]
    [<Bits 1>]  mutable dePipeB: int     // [17]
    [<Bits 1>]  mutable dePipeC: int     // [18]
    [<Bits 1>]  mutable rsvd1: int       // [19]
    [<Bits 1>]  mutable dePort: int      // [20]
    [<Bits 1>]  mutable rsvd2: int       // [21]
    [<Bits 1>]  mutable deMisc: int      // [22]
    [<Bits 1>]  mutable dePch: int       // [23]
    [<Bits 6>]  mutable rsvd3: int       // [29:24]
    [<Bits 1>]  mutable pcu: int         // [30]
    [<Bits 1>]  mutable masterControl: int // [31]
}

// GEN8_DE_PIPE_{ISR,IMR,IIR,IER}(pipe) = 0x44400/4/8/C + 0x10*pipe
let regDePipeIsr (pipe: int) = 0x44400 + pipe * 0x10
let regDePipeImr (pipe: int) = 0x44404 + pipe * 0x10
let regDePipeIir (pipe: int) = 0x44408 + pipe * 0x10
let regDePipeIer (pipe: int) = 0x4440C + pipe * 0x10
let regDePortIsr = 0x44440
let regDePortImr = 0x44444
let regDePortIir = 0x44448
let regDePortIer = 0x4444C
let regDeMiscIsr = 0x44460
let regDeMiscImr = 0x44464
let regDeMiscIir = 0x44468
let regDeMiscIer = 0x4446C
let regDeHpdIsr = 0x44470               // Gen11+
let regDeHpdImr = 0x44474
let regDeHpdIir = 0x44478
let regDeHpdIer = 0x4447C
let regGuMiscIsr = 0x444F0              // Gen11+
let regGuMiscImr = 0x444F4
let regGuMiscIir = 0x444F8
let regGuMiscIer = 0x444FC

// Bit numbers in DE_PIPE ISR/IMR/IIR/IER
let dePipeVblankBit = 0                 // GEN8_PIPE_VBLANK
let dePipeVsyncBit = 1
let dePipeScanLineBit = 2
// GEN9_PIPE_PLANE_FLIP_DONE(plane): plane 0..3 -> bits 3..6, plane 4..6 -> 16..18
let dePipePlaneFlipDoneBit (plane: int) = if plane >= 4 then 12 + plane else 3 + plane
let dePipeFifoUnderrunBit = 31

[<Struct; RawOverlay>]
type DePipeIrq = {
    [<Bits 1>]  mutable vblank: int          // [0]  GEN8_PIPE_VBLANK
    [<Bits 1>]  mutable vsync: int           // [1]  GEN8_PIPE_VSYNC
    [<Bits 1>]  mutable scanLineEvent: int   // [2]  GEN8_PIPE_SCAN_LINE_EVENT
    [<Bits 1>]  mutable plane1FlipDone: int  // [3]  GEN9_PIPE_PLANE1_FLIP_DONE
    [<Bits 1>]  mutable plane2FlipDone: int  // [4]
    [<Bits 1>]  mutable plane3FlipDone: int  // [5]
    [<Bits 1>]  mutable plane4FlipDone: int  // [6]
    [<Bits 1>]  mutable plane1Fault: int     // [7]
    [<Bits 1>]  mutable plane2Fault: int     // [8]
    [<Bits 1>]  mutable plane3Fault: int     // [9]
    [<Bits 1>]  mutable plane4Fault: int     // [10]
    [<Bits 1>]  mutable cursorFault: int     // [11]
    [<Bits 1>]  mutable rsvd0: int           // [12]
    [<Bits 1>]  mutable dsb0: int            // [13] GEN12_DSB_0_INT
    [<Bits 1>]  mutable dsb1: int            // [14]
    [<Bits 1>]  mutable dsb2: int            // [15]
    [<Bits 1>]  mutable plane5FlipDone: int  // [16] icl+
    [<Bits 1>]  mutable plane6FlipDone: int  // [17]
    [<Bits 1>]  mutable plane7FlipDone: int  // [18]
    [<Bits 1>]  mutable vblankUnmod: int     // [19] GEN12_PIPE_VBLANK_UNMOD
    [<Bits 1>]  mutable plane5Fault: int     // [20]
    [<Bits 1>]  mutable plane6Fault: int     // [21]
    [<Bits 1>]  mutable plane7Fault: int     // [22]
    [<Bits 1>]  mutable rsvd1: int           // [23]
    [<Bits 1>]  mutable pipedmcFlipqDone: int // [24] tgl-adl
    [<Bits 1>]  mutable pipedmcFault: int    // [25]
    [<Bits 1>]  mutable pipedmcInterrupt: int // [26]
    [<Bits 1>]  mutable rsvd2: int           // [27]
    [<Bits 1>]  mutable cdclkCrcDone: int    // [28]
    [<Bits 1>]  mutable cdclkCrcError: int   // [29]
    [<Bits 1>]  mutable rsvd3: int           // [30]
    [<Bits 1>]  mutable fifoUnderrun: int    // [31]
}

// ----------------------------------------------------------------------------
// Universal planes: PLANE_*(pipe, plane) = base + pipe*0x1000 + plane*0x100
// (plane 0 = PLANE_1 / primary).  Same addresses Gen9..Gen12.
// ----------------------------------------------------------------------------
let planeAddr (b0: int) (pipe: int) (plane: int) = b0 + pipe * 0x1000 + plane * 0x100
let regPlaneCtl (pipe: int) (plane: int) = planeAddr 0x70180 pipe plane
let regPlaneStride (pipe: int) (plane: int) = planeAddr 0x70188 pipe plane
let regPlanePos (pipe: int) (plane: int) = planeAddr 0x7018C pipe plane
let regPlaneSize (pipe: int) (plane: int) = planeAddr 0x70190 pipe plane
let regPlaneSurf (pipe: int) (plane: int) = planeAddr 0x7019C pipe plane
let regPlaneOffset (pipe: int) (plane: int) = planeAddr 0x701A4 pipe plane
let regPlaneSurfLive (pipe: int) (plane: int) = planeAddr 0x701AC pipe plane
let regPlaneColorCtl (pipe: int) (plane: int) = planeAddr 0x701CC pipe plane  // GLK+
let regPlaneWm (pipe: int) (plane: int) (level: int) = planeAddr 0x70240 pipe plane + level * 4
let regPlaneWmSagv (pipe: int) (plane: int) = planeAddr 0x70258 pipe plane      // Gen12
let regPlaneWmTrans (pipe: int) (plane: int) = planeAddr 0x70268 pipe plane
let regPlaneBufCfg (pipe: int) (plane: int) = planeAddr 0x7027C pipe plane
let regPlaneNv12BufCfg (pipe: int) (plane: int) = planeAddr 0x70278 pipe plane

// PLANE_CTL tiling field values (PLANE_CTL_TILED_*)
let planeTileLinear = 0
let planeTileX = 1
let planeTileY = 4
let planeTileYf = 5                     // also Tile-4 on DG2/MTL
// PLANE_CTL format field values (SKL encoding, field 27:24; ICL+ adds bit 23
// as the LSB of a 5-bit field which must be 0 for these values)
let planeFmtYuv422 = 0
let planeFmtNv12 = 1
let planeFmtXrgb2101010 = 2
let planeFmtXrgb8888 = 4
let planeFmtXrgb16161616f = 6
let planeFmtIndexed = 12
let planeFmtRgb565 = 14
// Stride unit (bytes per PLANE_STRIDE count) for linear / X / Y,Yf
let planeStrideUnitLinear = 64
let planeStrideUnitX = 512
let planeStrideUnitY = 128

// PLANE_CTL (Gen12).  Gen9 differences: bit 30 PIPE_GAMMA_ENABLE (ICL+: 30:28
// ARB_SLOTS); bit 23 PIPE_CSC_ENABLE (ICL+: format LSB); bits 5:4 ALPHA
// (TGL+: bit 4 MEDIA_DECOMPRESSION_ENABLE); bit 13 PLANE_GAMMA_DISABLE (TGL+:
// CLEAR_COLOR_DISABLE); bit 28 YUV_RANGE_CORRECTION_DISABLE (pre-ICL).
[<Struct; RawOverlay>]
type PlaneCtl = {
    [<Bits 2>]  mutable rotate: int          // [1:0]   0/90/180/270
    [<Bits 2>]  mutable rsvd0: int           // [3:2]
    [<Bits 1>]  mutable mediaDecomp: int     // [4]     TGL+ (Gen9: alpha 5:4 low bit)
    [<Bits 3>]  mutable rsvd1: int           // [7:5]
    [<Bits 1>]  mutable flipHorizontal: int  // [8]
    [<Bits 1>]  mutable asyncFlip: int       // [9]
    [<Bits 3>]  mutable tiled: int           // [12:10] planeTile*
    [<Bits 1>]  mutable clearColorDisable: int // [13]  TGL+ (Gen9: plane gamma disable)
    [<Bits 1>]  mutable trickleFeedDisable: int // [14]
    [<Bits 1>]  mutable renderDecomp: int    // [15]
    [<Bits 2>]  mutable yuv422Order: int     // [17:16]
    [<Bits 1>]  mutable yuvCscBt709: int     // [18]
    [<Bits 1>]  mutable yuv420YPlane: int    // [19]
    [<Bits 1>]  mutable orderRgbx: int       // [20]
    [<Bits 2>]  mutable keyEnable: int       // [22:21]
    [<Bits 1>]  mutable formatLsb: int       // [23]    ICL+ format bit 0 (Gen9: PIPE_CSC_ENABLE)
    [<Bits 4>]  mutable format: int          // [27:24] planeFmt*
    [<Bits 3>]  mutable arbSlots: int        // [30:28] ICL+
    [<Bits 1>]  mutable enable: int          // [31]
}

[<Struct; RawOverlay>]
type PlaneStride = {
    [<Bits 12>] mutable stride: int      // [11:0] in 64B (linear) / tile-width units
    [<Bits 20>] mutable rsvd0: int       // [31:12]
}

// PLANE_POS / PLANE_OFFSET: x in 15:0, y in 31:16
[<Struct; RawOverlay>]
type PlaneXY = {
    [<Bits 16>] mutable x: int           // [15:0]
    [<Bits 16>] mutable y: int           // [31:16]
}

// PLANE_SIZE: (width-1) in 15:0, (height-1) in 31:16
[<Struct; RawOverlay>]
type PlaneSize = {
    [<Bits 16>] mutable widthM1: int     // [15:0]
    [<Bits 16>] mutable heightM1: int    // [31:16]
}

// PLANE_SURF: GGTT address, 4K aligned; writing it arms the (async) flip.
[<Struct; RawOverlay>]
type PlaneSurf = {
    [<Bits 1>]  mutable asyncUpdate: int // [0]
    [<Bits 1>]  mutable rsvd0: int       // [1]
    [<Bits 1>]  mutable decrypt: int     // [2]
    [<Bits 9>]  mutable rsvd1: int       // [11:3]
    [<Bits 20>] mutable addr4k: int      // [31:12] GGTT address >> 12
}

// PLANE_BUF_CFG: DBUF block range. Gen9 10-bit fields, ICL 11, ADL-P+ 12,
// Xe3p 13 (Linux masks 12:0 and 28:16).
[<Struct; RawOverlay>]
type PlaneBufCfg = {
    [<Bits 13>] mutable start: int       // [12:0]
    [<Bits 3>]  mutable rsvd0: int       // [15:13]
    [<Bits 13>] mutable bufEnd: int      // [28:16]
    [<Bits 3>]  mutable rsvd1: int       // [31:29]
}

// PLANE_WM(level), PLANE_WM_TRANS, PLANE_WM_SAGV*
[<Struct; RawOverlay>]
type PlaneWm = {
    [<Bits 13>] mutable blocks: int      // [12:0]
    [<Bits 1>]  mutable rsvd0: int       // [13]
    [<Bits 13>] mutable lines: int       // [26:14]
    [<Bits 2>]  mutable rsvd1: int       // [28:27]
    [<Bits 1>]  mutable autoMinAlloc: int // [29]
    [<Bits 1>]  mutable ignoreLines: int // [30]
    [<Bits 1>]  mutable enable: int      // [31]
}

// ----------------------------------------------------------------------------
// Transcoder timing (base 0x60000 + trans*0x1000).  Gen9 also has the eDP
// transcoder at 0x6F000 (TRANSCODER_EDP_OFFSET); Gen12 has no eDP transcoder.
// All values are (count - 1).
// ----------------------------------------------------------------------------
let transAddr (b0: int) (trans: int) = b0 + trans * 0x1000
let regTransHtotal (trans: int) = transAddr 0x60000 trans
let regTransHblank (trans: int) = transAddr 0x60004 trans
let regTransHsync (trans: int) = transAddr 0x60008 trans
let regTransVtotal (trans: int) = transAddr 0x6000C trans
let regTransVblank (trans: int) = transAddr 0x60010 trans
let regTransVsync (trans: int) = transAddr 0x60014 trans
let regPipeSrc (pipe: int) = transAddr 0x6001C pipe       // _MMIO_TRANS2 on PIPESRC
let regTransDdiFuncCtl (trans: int) = transAddr 0x60400 trans
let regTglDpTpCtl (trans: int) = transAddr 0x60540 trans  // TGL+: DP_TP per transcoder
let regTglDpTpStatus (trans: int) = transAddr 0x60544 trans

// TRANS_HTOTAL / TRANS_VTOTAL: active-1 in 15:0, total-1 in 31:16
[<Struct; RawOverlay>]
type TransTotal = {
    [<Bits 16>] mutable activeM1: int    // [15:0]  HACTIVE / VACTIVE
    [<Bits 16>] mutable totalM1: int     // [31:16] HTOTAL / VTOTAL
}
// TRANS_HBLANK/HSYNC/VBLANK/VSYNC: start-1 in 15:0, end-1 in 31:16
[<Struct; RawOverlay>]
type TransStartEnd = {
    [<Bits 16>] mutable startM1: int     // [15:0]
    [<Bits 16>] mutable endM1: int       // [31:16]
}
// PIPESRC: NOTE height is the LOW half, width the HIGH half.
[<Struct; RawOverlay>]
type PipeSrc = {
    [<Bits 16>] mutable heightM1: int    // [15:0]
    [<Bits 16>] mutable widthM1: int     // [31:16]
}

// TRANS_DDI_FUNC_CTL (TGL+ layout; Gen9: port select is 30:28 = port,
// TGL+: 30:27 = port+1).
[<Struct; RawOverlay>]
type TransDdiFuncCtl = {
    [<Bits 1>]  mutable hdmiScrambling: int  // [0]
    [<Bits 3>]  mutable portWidth: int       // [3:1]  lanes-1
    [<Bits 1>]  mutable highTmdsCharRate: int // [4]
    [<Bits 1>]  mutable hdcpSelect: int      // [5]
    [<Bits 1>]  mutable scramblerResetFreq: int // [6]
    [<Bits 1>]  mutable scramblerCts: int    // [7]
    [<Bits 1>]  mutable dpVcPayloadAlloc: int // [8]
    [<Bits 1>]  mutable hdcpSignalling: int  // [9]
    [<Bits 2>]  mutable mstTransportSel: int // [11:10]
    [<Bits 3>]  mutable edpInput: int        // [14:12]
    [<Bits 1>]  mutable portSyncEnable: int  // [15]
    [<Bits 1>]  mutable phsync: int          // [16]
    [<Bits 1>]  mutable pvsync: int          // [17]
    [<Bits 2>]  mutable portSyncMasterSel: int // [19:18]
    [<Bits 3>]  mutable bpc: int             // [22:20] 0=8,1=10,2=6,3=12
    [<Bits 1>]  mutable rsvd0: int           // [23]
    [<Bits 3>]  mutable modeSelect: int      // [26:24] 0=HDMI,1=DVI,2=DP SST,3=DP MST
    [<Bits 4>]  mutable port: int            // [30:27] TGL: port+1, 0 = none
    [<Bits 1>]  mutable enable: int          // [31]
}

// ----------------------------------------------------------------------------
// Pipe registers (base 0x70000 + pipe*0x1000)
// ----------------------------------------------------------------------------
let pipeAddr (b0: int) (pipe: int) = b0 + pipe * 0x1000
let regPipeDsl (pipe: int) = pipeAddr 0x70000 pipe
let regTransConf (trans: int) = pipeAddr 0x70008 trans   // _MMIO_PIPE2: pipe offsets
let regPipeFrmCount (pipe: int) = pipeAddr 0x70040 pipe   // g4x+: 32-bit frame counter
let regPipeFlipCount (pipe: int) = pipeAddr 0x70044 pipe  // g4x+: 32-bit flip counter
// Legacy (pre-g4x) names for the same two addresses: PIPEFRAME (frame high
// 15:0) and PIPEFRAMEPIXEL (pixel 23:0, frame low 31:24).  Gen9/Gen12 i915
// uses PIPE_FRMCOUNT_G4X + the PIPEDSL scanline, not these layouts.
let regPipeFrame (pipe: int) = pipeAddr 0x70040 pipe
let regPipeFramePixel (pipe: int) = pipeAddr 0x70044 pipe

[<Struct; RawOverlay>]
type TransConf = {
    [<Bits 21>] mutable rsvd0: int       // [20:0]
    [<Bits 2>]  mutable interlace: int   // [22:21] TRANSCONF_INTERLACE_MASK_HSW
    [<Bits 7>]  mutable rsvd1: int       // [29:23]
    [<Bits 1>]  mutable state: int       // [30] TRANSCONF_STATE_ENABLE (RO)
    [<Bits 1>]  mutable enable: int      // [31] TRANSCONF_ENABLE
}

[<Struct; RawOverlay>]
type PipeDsl = {
    [<Bits 20>] mutable line: int        // [19:0] current scanline
    [<Bits 11>] mutable rsvd0: int       // [30:20]
    [<Bits 1>]  mutable currField: int   // [31]
}

[<Struct; RawOverlay>]
type PipeFrameLegacy = {
    [<Bits 16>] mutable frameHigh: int   // [15:0]
    [<Bits 16>] mutable rsvd0: int       // [31:16]
}
[<Struct; RawOverlay>]
type PipeFramePixelLegacy = {
    [<Bits 24>] mutable pixel: int       // [23:0]
    [<Bits 8>]  mutable frameLow: int    // [31:24]
}

// ----------------------------------------------------------------------------
// Display power: power wells, DC states, DBUF slices
// ----------------------------------------------------------------------------
let regPwrWellCtlBios = 0x45400         // HSW_PWR_WELL_CTL1
let regPwrWellCtlDriver = 0x45404       // HSW_PWR_WELL_CTL2
let regPwrWellCtlKvmr = 0x45408         // HSW_PWR_WELL_CTL3
let regPwrWellCtlDebug = 0x4540C        // HSW_PWR_WELL_CTL4
let regPwrWellCtlAuxDriver = 0x45444    // ICL_PWR_WELL_CTL_AUX2
let regPwrWellCtlDdiDriver = 0x45454    // ICL_PWR_WELL_CTL_DDI2
// well i: state = bit 2i, request = bit 2i+1.  ICL+ PW_1..PW_5 = idx 0..4;
// Gen9: PW_1 = 14, PW_2 = 15, MISC_IO = 0, DDI_A_E = 1, B..D = 2..4.
let pwrWellStateBit (idx: int) = idx * 2
let pwrWellReqBit (idx: int) = idx * 2 + 1
let pwrWellIdxPw1 = 0
let pwrWellIdxPw2 = 1
let pwrWellIdxPw3 = 2
let pwrWellIdxPw4 = 3
let pwrWellIdxPw5 = 4
let regDcStateEn = 0x45504              // DC_STATE_EN (not a power-well register)

// DBUF_CTL_S(slice), 0-based slice numbering (display 13+ naming)
let regDbufCtlS0 = 0x45008
let regDbufCtlS1 = 0x44FE8
let regDbufCtlS2 = 0x44300             // Gen12 4-slice parts only
let regDbufCtlS3 = 0x44304
[<Struct; RawOverlay>]
type DbufCtl = {
    [<Bits 16>] mutable rsvd0: int       // [15:0]
    [<Bits 3>]  mutable minTrackerStateService: int // [18:16] ADL-P+
    [<Bits 5>]  mutable trackerStateService: int    // [23:19]
    [<Bits 6>]  mutable rsvd1: int       // [29:24]
    [<Bits 1>]  mutable powerState: int  // [30] DBUF_POWER_STATE
    [<Bits 1>]  mutable powerRequest: int // [31] DBUF_POWER_REQUEST
}

// ----------------------------------------------------------------------------
// Clocks / PLLs
// ----------------------------------------------------------------------------
let regCdclkCtl = 0x46000
let regDpll0Enable = 0x46010            // ICL+ _DPLL0_ENABLE (Gen9: LCPLL1_CTL)
let regDpll1Enable = 0x46014            // ICL+ _DPLL1_ENABLE (Gen9: LCPLL2_CTL)
let regAdlsDpll2Enable = 0x46018        // ADL-S DPLL2
let regTbtPllEnable = 0x46020
let regAdlsDpll3Enable = 0x46030        // ADL-S DPLL3 (== _MG_PLL1_ENABLE)
let regMgPllEnable (tc: int) = 0x46030 + tc * 4      // ICL/TGL MG_PLL1..4
let regPortTcPllEnable (tc: int) = 0x46038 + tc * 8  // ADL-P PORTTC1/2
let regCdclkPllEnable = 0x46070         // BXT_DE_PLL_ENABLE (Gen11+ CDCLK PLL)
// ICL_DPLL_ENABLE(id) for ADL-S DPLL0..3
let regAdlsDpllEnable (id: int) = if id < 3 then 0x46010 + id * 4 else 0x46030

[<Struct; RawOverlay>]
type PllEnable = {
    [<Bits 22>] mutable rsvd0: int       // [21:0]
    [<Bits 1>]  mutable freqReqAck: int  // [22] BXT_DE_PLL_FREQ_REQ_ACK (CDCLK PLL only)
    [<Bits 1>]  mutable freqReq: int     // [23] BXT_DE_PLL_FREQ_REQ     (CDCLK PLL only)
    [<Bits 2>]  mutable rsvd1: int       // [25:24]
    [<Bits 1>]  mutable powerState: int  // [26] PLL_POWER_STATE
    [<Bits 1>]  mutable powerEnable: int // [27] PLL_POWER_ENABLE
    [<Bits 2>]  mutable rsvd2: int       // [29:28]
    [<Bits 1>]  mutable lock: int        // [30] PLL_LOCK
    [<Bits 1>]  mutable enable: int      // [31] PLL_ENABLE
}

// ----------------------------------------------------------------------------
// DDI / DP: per-port blocks, port stride 0x100.  ADL-S ports: A (0) and
// TC1..TC4 (= enum port D..G, 3..6).
// ----------------------------------------------------------------------------
let portAddr (b0: int) (port: int) = b0 + port * 0x100
let regDdiBufCtl (port: int) = portAddr 0x64000 port
let regDpTpCtl (port: int) = portAddr 0x64040 port      // pre-TGL (Gen9) per port
let regDpTpStatus (port: int) = portAddr 0x64044 port
let regDpAuxCtl (auxCh: int) = portAddr 0x64010 auxCh   // aux_ch A.., USBC1 = D
let regDpAuxData (auxCh: int) (i: int) = portAddr 0x64014 auxCh + i * 4  // 5 dwords

[<Struct; RawOverlay>]
type DdiBufCtl = {
    [<Bits 1>]  mutable rsvd0: int       // [0]
    [<Bits 3>]  mutable portWidth: int   // [3:1]  lanes: 1->0, 2->1, 3->4, 4->3
    [<Bits 1>]  mutable aLanes4: int     // [4]    DDI_A_4_LANES
    [<Bits 1>]  mutable rsvd1: int       // [5]
    [<Bits 1>]  mutable tcPhyOwnership: int // [6]
    [<Bits 1>]  mutable isIdle: int      // [7]    DDI_BUF_IS_IDLE (RO)
    [<Bits 8>]  mutable laneStagger: int // [15:8]
    [<Bits 1>]  mutable portReversal: int // [16]
    [<Bits 1>]  mutable rsvd2: int       // [17]
    [<Bits 2>]  mutable portData: int    // [19:18]
    [<Bits 4>]  mutable phyLinkRate: int // [23:20]
    [<Bits 4>]  mutable transSelect: int // [27:24] DDI_BUF_EMP / trans select
    [<Bits 3>]  mutable rsvd3: int       // [30:28]
    [<Bits 1>]  mutable enable: int      // [31]
}

// DP_TP_CTL link-train field values
let dpTpLinkTrainPat1 = 0
let dpTpLinkTrainPat2 = 1
let dpTpLinkTrainIdle = 2
let dpTpLinkTrainNormal = 3
let dpTpLinkTrainPat3 = 4
let dpTpLinkTrainPat4 = 5

[<Struct; RawOverlay>]
type DpTpCtl = {
    [<Bits 7>]  mutable rsvd0: int       // [6:0]
    [<Bits 1>]  mutable scrambleDisable: int // [7]
    [<Bits 3>]  mutable linkTrain: int   // [10:8] dpTpLinkTrain*
    [<Bits 4>]  mutable rsvd1: int       // [14:11]
    [<Bits 1>]  mutable fdiAutotrain: int // [15]
    [<Bits 2>]  mutable rsvd2: int       // [17:16]
    [<Bits 1>]  mutable enhancedFrame: int // [18]
    [<Bits 2>]  mutable tp4Select: int   // [20:19]
    [<Bits 4>]  mutable rsvd3: int       // [24:21]
    [<Bits 1>]  mutable forceAct: int    // [25]
    [<Bits 1>]  mutable rsvd4: int       // [26]
    [<Bits 1>]  mutable modeMst: int     // [27]
    [<Bits 2>]  mutable rsvd5: int       // [29:28]
    [<Bits 1>]  mutable fecEnable: int   // [30]
    [<Bits 1>]  mutable enable: int      // [31]
}

[<Struct; RawOverlay>]
type DpTpStatus = {
    [<Bits 24>] mutable rsvd0: int       // [23:0]
    [<Bits 1>]  mutable actSent: int     // [24]
    [<Bits 1>]  mutable idleDone: int    // [25]
    [<Bits 2>]  mutable rsvd1: int       // [27:26]
    [<Bits 1>]  mutable fecEnableLive: int // [28]
    [<Bits 3>]  mutable rsvd2: int       // [31:29]
}

// DP_AUX_CH_CTL (SKL+ layout).  AUX request header byte: native write 0x8,
// native read 0x9, i2c write 0x0, i2c read 0x1, MOT flag 0x4.
let dpAuxNativeWrite = 0x8
let dpAuxNativeRead = 0x9
let dpAuxI2cWrite = 0x0
let dpAuxI2cRead = 0x1
let dpAuxI2cMot = 0x4
[<Struct; RawOverlay>]
type DpAuxCtl = {
    [<Bits 5>]  mutable syncPulse: int   // [4:0]   (count-1)
    [<Bits 5>]  mutable fwSyncPulse: int // [9:5]   (count-1)
    [<Bits 1>]  mutable rsvd0: int       // [10]
    [<Bits 1>]  mutable tbtIo: int       // [11]    icl+
    [<Bits 1>]  mutable gtcData: int     // [12]
    [<Bits 1>]  mutable fsData: int      // [13]
    [<Bits 1>]  mutable psrData: int     // [14]
    [<Bits 1>]  mutable aksvSelect: int  // [15]
    [<Bits 4>]  mutable rsvd1: int       // [19:16] (MTL+: 19 power req, 18 power status)
    [<Bits 5>]  mutable messageSize: int // [24:20] bytes
    [<Bits 1>]  mutable receiveError: int // [25]  W1C
    [<Bits 2>]  mutable timeOut: int     // [27:26]
    [<Bits 1>]  mutable timeOutError: int // [28]  W1C
    [<Bits 1>]  mutable interrupt: int   // [29]
    [<Bits 1>]  mutable isDone: int       // [30]   W1C
    [<Bits 1>]  mutable sendBusy: int    // [31]   write 1 to start
}

// ----------------------------------------------------------------------------
// Panel power sequencer (south display / PCH block on Gen9 and Gen12):
// PP_STATUS(i) = 0xC7200 + i*0x100, PP_CONTROL(i) = 0xC7204 + i*0x100
// ----------------------------------------------------------------------------
let regPpStatus (idx: int) = 0xC7200 + idx * 0x100
let regPpControl (idx: int) = 0xC7204 + idx * 0x100
let regPpOnDelays (idx: int) = 0xC7208 + idx * 0x100
let regPpOffDelays (idx: int) = 0xC720C + idx * 0x100
let ppSeqStateOffIdle = 0x0
let ppSeqStateOnIdle = 0x8
let ppUnlockKey = 0xABCD                // PP_CONTROL[31:16] unlock value

[<Struct; RawOverlay>]
type PpStatus = {
    [<Bits 4>]  mutable seqState: int    // [3:0]   PP_SEQUENCE_STATE
    [<Bits 23>] mutable rsvd0: int       // [26:4]
    [<Bits 1>]  mutable cycleDelayActive: int // [27]
    [<Bits 2>]  mutable sequence: int    // [29:28] 0 none,1 up,2 down
    [<Bits 1>]  mutable ready: int       // [30]
    [<Bits 1>]  mutable on: int          // [31]    PP_ON
}

[<Struct; RawOverlay>]
type PpControl = {
    [<Bits 1>]  mutable powerOn: int     // [0]  PANEL_POWER_ON (target)
    [<Bits 1>]  mutable powerReset: int  // [1]
    [<Bits 1>]  mutable blcEnable: int   // [2]  EDP_BLC_ENABLE
    [<Bits 1>]  mutable forceVdd: int    // [3]  EDP_FORCE_VDD
    [<Bits 5>]  mutable powerCycleDelay: int // [8:4]
    [<Bits 7>]  mutable rsvd0: int       // [15:9]
    [<Bits 16>] mutable unlock: int      // [31:16]
}

// ----------------------------------------------------------------------------
// DSB (Display State Buffer, TGL+): DSB_*(pipe, id) = 0x70B00 + pipe*0x1000 + id*0x100
// ----------------------------------------------------------------------------
let dsbAddr (pipe: int) (id: int) = 0x70B00 + pipe * 0x1000 + id * 0x100
let regDsbHead (pipe: int) (id: int) = dsbAddr pipe id
let regDsbTail (pipe: int) (id: int) = dsbAddr pipe id + 0x4
let regDsbCtrl (pipe: int) (id: int) = dsbAddr pipe id + 0x8
let regDsbInterrupt (pipe: int) (id: int) = dsbAddr pipe id + 0x28
let regDsbCurrentHead (pipe: int) (id: int) = dsbAddr pipe id + 0x2C
let dsbCount = 3
let dsbOpNoop = 0x0
let dsbOpMmioWrite = 0x1
let dsbOpWaitUsec = 0x2
let dsbOpWaitScanline = 0x3
let dsbOpWaitVblanks = 0x4
let dsbOpWaitDslIn = 0x5
let dsbOpWaitDslOut = 0x6
let dsbOpInterrupt = 0x7
let dsbOpIndexedWrite = 0x9
let dsbOpPoll = 0xA
let dsbOpGosub = 0xC                    // PTL+ (upper dword: head<<26 | tail, in 64B units)

[<Struct; RawOverlay>]
type DsbCtrl = {
    [<Bits 1>]  mutable statusBusy: int  // [0]
    [<Bits 7>]  mutable rsvd0: int       // [7:1]
    [<Bits 1>]  mutable nonPosted: int   // [8]
    [<Bits 7>]  mutable rsvd1: int       // [15:9]
    [<Bits 1>]  mutable halt: int        // [16]
    [<Bits 10>] mutable rsvd2: int       // [26:17]
    [<Bits 1>]  mutable waitForLineIn: int // [27]
    [<Bits 1>]  mutable waitForVblank: int // [28]
    [<Bits 1>]  mutable bufReiterate: int // [29]
    [<Bits 1>]  mutable rsvd3: int       // [30]
    [<Bits 1>]  mutable enable: int      // [31]
}

// Upper dword of a DSB instruction (lower dword = data)
[<Struct; RawOverlay>]
type DsbInsnHi = {
    [<Bits 20>] mutable reg: int         // [19:0] DSB_REG_VALUE_MASK
    [<Bits 4>]  mutable byteEn: int      // [23:20] DSB_BYTE_EN
    [<Bits 8>]  mutable opcode: int      // [31:24] dsbOp*
}
