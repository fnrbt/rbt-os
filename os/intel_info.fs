[<AutoOpen>]
module IntelInfo

// ============================================================================
// Display device info (track J2), the OS counterpart of i915's
// intel_display_device_info: one static record per platform, selected at
// bind from the PCI id.  Generic modeset code asks it capabilities (PHY type
// of a port, DBUF slices, feature bits) and never "which platform is this".
// Per-PHY code is reached by a dispatch on the port's PHY type.
//
// Adding a platform = a new info record in intel_platforms.fs, plus a PHY /
// PLL module only when the platform brings a genuinely new PHY.
// ============================================================================

// PHY types (port -> PHY module).
let phyCombo = 1        // ICL+ combo PHY (DDI A..E on TGL/ADL)
let phyDkl = 2          // Dekel Type-C PHY (TGL, ADL-P TC1..)
let phySnps = 3         // Synopsys PHY (DG2)               (no module yet)
let phyC10 = 4          // MTL+ C10                         (no module yet)
let phyC20 = 5          // MTL+ C20                         (no module yet)
let phyTypeMax = 6

// Power-well layouts (names as fakegpu Platform.PowerWellMap).
let pwTgl = 1       // tgl_power_wells_main: PW_1 (pipe A), PW_2, PW_3..PW_5 = pipes B..D
let pwXelpd = 2     // xelpd_power_wells_main: PW_1, PW_2, PW_A..PW_D (idx 5..8) = pipes A..D
let pwSkl = 3       // skl_power_wells_main: PW_1 (pipe A, DDI A/E), PW_2 (pipes B/C, DDI B..D)

// Type-C register layout for each platform family.
let tcfNone = 0
let tcfAdlp = 1
let tcfTgl = 2

// Feature / workaround bits (mdHas).
let featCdclkCrawl = 1 <<< 0         // CDCLK PLL ratio change by crawling (ADL-P)
let featDdbFixedSlices = 1 <<< 1     // per-pipe DBUF slice map + MBUS DDB offset (ADL-P)
let featSagvWmZero = 1 <<< 2         // PLANE_WM_SAGV written 0
let featPlaneCtlB28 = 1 <<< 3        // PLANE_CTL bit 28 set by i915 on display 13
let featSetCtxLatency = 1 <<< 4      // TRANS_SET_CONTEXT_LATENCY exists (cleared)
let featVblankStartZero = 1 <<< 5    // TRANS_VBLANK start field written 0
let featPipeArbCtl = 1 <<< 6         // PIPE_ARB_CTL bit 13 at transcoder enable
let featMbusXelpd = 1 <<< 7          // MBUS / BW_BUDDY init as display 13
let featErrFatalMask = 1 <<< 8       // XELPD_DISPLAY_ERR_FATAL_MASK all ones
let featWa14011508470 = 1 <<< 9      // GEN8_CHICKEN_DCPR_1 bit 15
let featNorthTcHpd = 1 <<< 10        // Type-C DP-alt / TBT HPD in the north DE
let featCdclkSquash = 1 <<< 11       // CDCLK by squash waveform at a fixed VCO (DG2)
let featNoPcodeCdclk = 1 <<< 12      // no PCU CDCLK prepare / voltage handshake (DG2)
let featRawclkDg1 = 1 <<< 13         // 38.4 MHz rawclk: PCH_RAWCLK_FREQ num 2 / den 4 / div 37
let featSnpsCal = 1 <<< 14           // wait for SNPS PHY calibration at core init
let featDbufDg2 = 1 <<< 15           // dg2_allowed_dbufs slice map
let featSklDpll = 1 <<< 16           // SKL/KBL shared DPLL0..3 (LCPLL1/2, WRPLL1/2, DPLL_CTRL1/2)
let featSklDdb = 1 <<< 17            // SKL/KBL single-slice 892-block DDB
let featSklCdclk = 1 <<< 18          // SKL/KBL CDCLK_CTL freq select (bits 27:26)
let featSklBufTrans = 1 <<< 19       // SKL/KBL pre-ICL DDI_BUF_TRANS + DISPIO_CR_TX_BMU_CR0 iboost

// One output slot (connector) of a platform.
type PortInfo =
    { Port: int         // DDI index (A = 0)
      Phy: int          // combo PHY index (phyCombo ports), else -1
                        // (SNPS ports: the SNPS PHY index)
      PhyType: int
      Tc: int           // Type-C port index (TCn = Tc + 1), else -1
      SdeBit: int       // SDE (PCH) ISR / IMR bit
      HpdCtl: int     // pulse status in 0 = SHOTPLUG_CTL_DDI, 1 = SHOTPLUG_CTL_TC
      HpdShift: int   // nibble shift in that register
      GmbusPin: int     // GMBUS pin pair
      Label: int        // printed "(TCn)" when > 0
      TransClk: int }   // TRANS_CLK_SEL value (bits 31:28 field, unshifted)

type DispInfo =
    { Name: string
      DisplayVer: int           // display version
      Pipes: int
      Ports: PortInfo[]
      PowerWells: int           // pwTgl / pwXelpd (intel_display_power_map.c)
      HasTypeC: int             // 1: Type-C ports (FIA / TCSS / PHY ownership)
      TcFlavor: int             // Type-C register layout (tcf*)
      IsDgfx: int               // 1: discrete (VBT may come from SPI flash)
      HasEdp: int               // 1: slot 0 is the eDP panel (port A behind the PPS)
      RefKHz: int               // fixed display refclk (kHz), 0 = read DSSM
      ComboPhys: int
      PhyMiscMask: int          // combo PHYs with PHY_MISC
      PhyMasterMask: int        // combo PHYs that are compensation masters
      DbufSlices: int
      DbufTracker: int          // DBUF_CTL tracker state service field value
      Cdclk19: int[]            // (cdclk, ratio) pairs per refclk
      Cdclk24: int[]
      Cdclk38: int[]
      CdclkSquash: int[]        // squash waveform per Cdclk38 row (featCdclkSquash)
      PllCount: int             // combo DPLLs
      DpclkaHiPhy: int          // first combo PHY on DPCLKA_CFGCR1 (99 = none)
      DpclkaMod: int            // select shift = (phy % mod) * 2
      TransDpHbr: int[]         // combo buf-trans: DP up to HBR
      TransDpHbr2: int[]        //                  DP above HBR
      TransHdmi: int[]          //                  HDMI
      PipeChicken: int          // PIPE_CHICKEN value
      Feat: int }

// The platform records are static data built at boot-time module init
// (kernel heap, never moved), like i915's const intel_display_device_info:
// a GC-heap record stored in a global would dangle after the owning proc's
// next collection (the collector's only roots are the stack and the cleaner
// table).  Bind only selects one (mdPlatIdx).  For the same reason PHY
// dispatch is a match on the port's PHY type in one place per operation
// (intel_pll.fs / intel_modeset.fs), not a closure table.
let mutable mdPlatIdx = -1
let mutable mdSklSku = 0
let mutable mdSklIsKbl = 0
let mutable mdPchIsCnp = 0
