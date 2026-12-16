/// Platform descriptor: everything the model branches on per device,
/// computed once from --platform.  Model code tests capabilities (display
/// version, the PHY behind each port, power-well layout, DBUF slices, ...),
/// never the platform name, so a new platform is a new descriptor plus the
/// blocks that are genuinely new.  dGPU-only units hang off the IsDgfx hooks:
/// MMIO range handlers (State.fs MmioHandler, Mmio.fs) and the memory-target
/// resolver (MemTarget.fs, Mem.resolve).
module FakeGpu.Platform

/// The PHY behind an enum port (A = 0 .. I = 8).
[<Struct>]
type PortPhy =
    | NoPort
    /// Combo PHY by enum phy (0 = PHY A): MMIO block Platform.comboPhyBase.
    | Combo of phy: int
    /// Type-C port TCn (0-based tc index), Dekel PHY behind the FIA/TCSS.
    | TypeC of tc: int
    /// Synopsys PHY by enum phy (DG2 XE_HPD: ports A, B, C, D_XELPD, TC1).
    | Snps of snps: int

/// Display power-well layout (intel_display_power_map.c).
type PowerWellMap =
    /// tgl_power_wells_main: PW_1 (pipe A), PW_2, PW_3..PW_5 = pipes B..D.
    | TglWells
    /// xelpd_power_wells_main: PW_1, PW_2, PW_A..PW_D (idx 5..8) = pipes A..D.
    | XelpdWells

/// The board's external DP/HDMI connector when it is not on a Type-C port:
/// the port and its south (SDE) hotplug pin and GMBUS pin.
type ExtWiring =
    { /// enum port
      Port: int
      /// SDEISR live-status bit
      SdeBit: uint32
      /// SHOTPLUG_CTL_DDI (0xC4030) / SHOTPLUG_CTL_TC (0xC4034) and the pin's nibble
      HpdCtl: int
      HpdShift: int
      HpdName: string
      /// GMBUS pin pair (DDC)
      GmbusPin: uint32 }

/// Type-C PHY flavour: how i915 drives the TCSS (intel_tc.c phy ops).
type TcFlavor =
    /// tgl_tc_phy_ops: display takes PHY ownership in the FIA
    /// (PORT_TX_DFLEXDPCSSS DP_PHY_MODE_STATUS_NOT_SAFE), blocks TC-cold
    /// through pcode (TGL_PCODE_TCCOLD) and reads live status from the FIA.
    | TcTgl
    /// adlp_tc_phy_ops: ownership in DDI_BUF_CTL (TC_PHY_OWNERSHIP), TC-cold
    /// blocked by the AUX USBC/TBT power wells, IOM state in TCSS_DDI_STATUS.
    | TcAdlp

/// How this platform's VBT describes a Type-C port's child device: DVO port
/// for DP and HDMI, AUX channel (DP_AUX_x) and DDC pin (intel_bios.c
/// port/aux/ddc maps).
type TcVbt = { DvoDp: int; DvoHdmi: int; Aux: int; DdcPin: int }

/// One QGV point: (dclk in 16.667 MHz units, tRP, tRCD, tRDPRE, tRAS) in dclk.
type QgvPoint = uint32 * uint32 * uint32 * uint32 * uint32

[<NoComparison; NoEquality>]
type PlatformDesc =
    { /// --platform name: adl-s | adl-p | dg2
      Name: string
      /// Default PCI device ID.
      DeviceId: uint16
      /// Discrete GPU: local memory (LMEM), no GMADR aperture, no OpRegion.
      IsDgfx: bool
      /// Graphics IP version * 100 + release (1200 = Xe-LP, 1255 = Xe-HPG).
      GraphicsVer: int
      /// Display IP version (12 = ADL-S XE_D, 13 = ADL-P XE_LPD / DG2 XE_HPD).
      /// 13+: TRANS_SET_CONTEXT_LATENCY vblank start, DPT for tiled planes.
      DisplayVer: int
      /// PHY per enum port A..I.
      Ports: PortPhy[]
      /// Type-C (Dekel/FIA/TCSS) ports exist.
      HasTypeC: bool
      /// South display (SDE) on a PCH (ADL-S/ADL-P: PCH_ADP, DG2: PCH_DG2).
      HasPch: bool
      PowerWells: PowerWellMap
      /// DBUF slices (DBUF_CTL_S1..S4).
      DbufSlices: int
      /// FBC instances (FBC_A, FBC_B).
      FbcInstances: int
      /// Laptop: eDP panel behind the panel power sequencer, BIOS-programmed
      /// backlight PWM, firmware OpRegion and reserved stolen memory.
      Laptop: bool
      /// External connector when not on a Type-C port.
      Ext: ExtWiring
      /// DMC: the main DMC's vblank-A HRR event handler is not restored
      /// after DC6 (ADL-S; i915 fixup_dmc_evt zeroes it up front).
      Dc6LosesHrrHandler: bool
      /// pcode MEM_SS_INFO: DRAM type (0 DDR4, 2 LPDDR5), channels, QGV points.
      DramType: uint32
      DramChannels: uint32
      QgvPoints: QgvPoint[]
      /// MMIO register space i915 maps from BAR0 (2 MiB iGPU, 4 MiB dGPU).
      MmioSize: int
      /// PCI revision ID of the production part (i915 maps it to the GT /
      /// display stepping, intel_step.c / intel_display_device.c).
      PciRevision: byte
      /// Type-C PHY flavour and the VBT child conventions per TC port.
      TcFlavor: TcFlavor
      TcVbt: TcVbt[]
      /// PLL enable registers besides DPLL0/1 / the CDCLK PLL: TBT_PLL_ENABLE
      /// and the per-TC-port PLL enables (ADL-P ADLP_PORTTC_PLL_ENABLE,
      /// TGL MG_PLL_ENABLE).
      TcPllRegs: int list
      /// VBT header signature (20 bytes) and the OpRegion BIOS version string.
      VbtSignature: string
      BiosName: string }

/// Combo PHY MMIO base per enum phy (A, B, C, D, E) (_ICL_COMBOPHY).
let comboPhyBase = [| 0x162000; 0x6C000; 0x160000; 0x161000; 0x16B000 |]

/// ADL-S: port A = PHY A, ports D..G (TC1..TC4 naming) = combo PHYs B..E.
let adlS =
    { Name = "adl-s"; DeviceId = 0x4680us; IsDgfx = false; GraphicsVer = 1200; DisplayVer = 12
      Ports = [| Combo 0; NoPort; NoPort; Combo 1; Combo 2; Combo 3; Combo 4; NoPort; NoPort |]
      HasTypeC = false; HasPch = true; PowerWells = TglWells; DbufSlices = 2; FbcInstances = 1
      Laptop = false
      Ext = { Port = 5; SdeBit = 1u <<< 26; HpdCtl = 0xC4034; HpdShift = 8; HpdName = "TC3"; GmbusPin = 11u }
      Dc6LosesHrrHandler = true
      // dual-channel DDR4-3200, QGV DDR4-2133..3200
      DramType = 0u; DramChannels = 2u
      QgvPoints = [| (64u, 15u, 15u, 8u, 35u); (80u, 19u, 19u, 10u, 43u); (88u, 21u, 21u, 11u, 47u); (96u, 22u, 22u, 12u, 52u) |]
      MmioSize = 0x200000
      // 0x0C: ADL-S GT D0 / display C0, ADL-P display D0 ("rev 0c" in lspci)
      PciRevision = 0x0Cuy
      TcFlavor = TcAdlp; TcVbt = [||]; TcPllRegs = []
      VbtSignature = "$VBT ALDERLAKE-P    "; BiosName = "ADL-P fake BIOS" }

/// ADL-P: ports A, B = combo PHYs A, B; ports D..G = Type-C TC1..TC4.
let adlP =
    { adlS with
        Name = "adl-p"; DeviceId = 0x46A6us; DisplayVer = 13
        Ports = [| Combo 0; Combo 1; NoPort; TypeC 0; TypeC 1; TypeC 2; TypeC 3; NoPort; NoPort |]
        HasTypeC = true; PowerWells = XelpdWells; DbufSlices = 4; FbcInstances = 2
        Laptop = true
        Ext = { Port = 1; SdeBit = 1u <<< 17; HpdCtl = 0xC4030; HpdShift = 4; HpdName = "DDI-B"; GmbusPin = 2u }
        Dc6LosesHrrHandler = false
        // LPDDR5-4800, 4 channels (x16 subchannels)
        DramType = 2u; DramChannels = 4u
        QgvPoints = [| (64u, 19u, 19u, 10u, 45u); (80u, 24u, 24u, 12u, 56u); (112u, 33u, 33u, 17u, 78u); (144u, 43u, 43u, 22u, 101u) |]
        // xelpd_port_mapping DVO_PORT_DPF..DPI / HDMIF..I, adlp_aux_ch_map
        // DP_AUX_F..I, adlp_ddc_pin_map: VBT ADLP_DDC_BUS_PORT_TC1..4 (3..6)
        // -> GMBUS pins 9..12
        TcVbt = [| for tc in 1..4 -> { DvoDp = 11 + 2 * tc; DvoHdmi = 12 + 2 * tc; Aux = 0x50 + 0x10 * tc; DdcPin = 2 + tc } |]
        // TBT_PLL_ENABLE, ADLP_PORTTC_PLL_ENABLE(tc) = 0x46038 + 8 * tc
        TcPllRegs = [ 0x46020; 0x46038; 0x46040; 0x46048; 0x46050 ] }

/// TGL-UP3 (Tiger Lake GT2, 8086:9A49, the "tigerlake uy" subplatform):
/// display 12 with combo PHYs A, B on ports A, B (no DDI C: i915's port_mask
/// leaves it out) and six Type-C ports TC1..TC6 (ports D..I, Dekel PHYs,
/// FIA1..3), PCH_TGP south display, the TGL power-well map, laptop
/// (eDP + OpRegion).  PCI revision 1 ("rev 01" on i5/i7-11x5G7): GT B0,
/// display C0 (tgl_uy_revids / tgl_uy_steppings).
let tgl =
    { adlP with
        Name = "tgl"; DeviceId = 0x9A49us; DisplayVer = 12
        Ports = [| Combo 0; Combo 1; NoPort; TypeC 0; TypeC 1; TypeC 2; TypeC 3; TypeC 4; TypeC 5 |]
        PowerWells = TglWells; DbufSlices = 2; FbcInstances = 1
        // LPDDR4x-4267, 4 channels
        DramType = 3u; DramChannels = 4u
        PciRevision = 0x01uy
        TcFlavor = TcTgl
        // default port_mapping DVO_PORT_DPD..DPI / HDMID..I, direct_aux_ch_map
        // DP_AUX_D..I, icp_ddc_pin_map: VBT ICL_DDC_BUS_PORT_1..TGL_DDC_BUS_PORT_6
        // (4..9) -> GMBUS pins 9..14
        TcVbt =
            [| { DvoDp = 9; DvoHdmi = 3; Aux = 0x30; DdcPin = 4 }
               { DvoDp = 11; DvoHdmi = 12; Aux = 0x50; DdcPin = 5 }
               { DvoDp = 13; DvoHdmi = 14; Aux = 0x60; DdcPin = 6 }
               { DvoDp = 15; DvoHdmi = 16; Aux = 0x70; DdcPin = 7 }
               { DvoDp = 17; DvoHdmi = 18; Aux = 0x80; DdcPin = 8 }
               { DvoDp = 19; DvoHdmi = 20; Aux = 0x90; DdcPin = 9 } |]
        // TBT_PLL_ENABLE, MG_PLL_ENABLE(tc) = 0x46030 + 4 * tc
        TcPllRegs = 0x46020 :: [ for tc in 0..5 -> 0x46030 + 4 * tc ]
        VbtSignature = "$VBT TIGERLAKE      "; BiosName = "TGL fake BIOS" }

/// Arc A380 (DG2-G11); the DG2-only units are Dg2.fs (track G6).  XE_HPD
/// display (xe_hpd_display = XE_LPD features + CDCLK squash): ports A, B,
/// C, D_XELPD (enum port 7) and TC1 (enum port 3), all Synopsys PHYs;
/// intel_port_to_phy maps D_XELPD -> PHY D and TC1 -> PHY F.  DBUF slices,
/// FBC and power wells as XE_LPD (adlP).  External connector: HDMI on DDI B
/// (SDE DDI-B pin, GMBUS pin 2), as on the Intel CI DG2 board (bat-dg2-14
/// HDMI-A-2) and in the model's DG2 VBT.
let dg2 =
    { adlP with
        Name = "dg2"; DeviceId = 0x56A5us; IsDgfx = true; GraphicsVer = 1255; DisplayVer = 13
        Ports = [| Snps 0; Snps 1; Snps 2; Snps 5; NoPort; NoPort; NoPort; Snps 3; NoPort |]
        HasTypeC = false; Laptop = false; Dc6LosesHrrHandler = false
        MmioSize = 0x400000
        TcVbt = [||]; TcPllRegs = [] }

/// Raptor Lake-S (UHD 770 in 13th/14th gen desktop parts, 8086:A780): an
/// ADL-S subplatform to i915 (raptorlake_s) with the same display and GT.
/// What differs is identity and policy: revid 0x04 (GT D0, display D0:
/// adls_rpls_revids / adl_s_rpl_s_steppings) and GuC submission on by
/// default (intel_uc.c: only non-RPL ADL-S stays HuC-only).
let rplS =
    { adlS with
        Name = "rpl-s"; DeviceId = 0xA780us; PciRevision = 0x04uy
        // DDR5-5600, 2 channels; QGV DDR5-4000..5600
        DramType = 1u
        QgvPoints = [| (120u, 28u, 28u, 14u, 64u); (144u, 34u, 34u, 17u, 77u); (168u, 40u, 40u, 20u, 90u) |] }

/// Raptor Lake-P (Iris Xe in 13th gen P-series laptops, 8086:A7A0): an
/// ADL-P subplatform (raptorlake_p) with the ADL-P display, CDCLK table and
/// Type-C; revid 0x04 (GT C0, display E0: adlp_rplp_revids /
/// adl_p_rpl_pu_steppings).
let rplP =
    { adlP with
        Name = "rpl-p"; DeviceId = 0xA7A0us; PciRevision = 0x04uy
        BiosName = "RPL-P fake BIOS" }

let all = [ adlS; adlP; tgl; rplS; rplP; dg2 ]

/// Descriptor of an --platform value (adl-s for anything unknown, like the
/// option parser's default).
let ofName (name: string) =
    match all |> List.tryFind (fun d -> d.Name = name) with
    | Some d -> d
    | None -> adlS

/// The PHY behind enum port `port` (NoPort outside A..I).
let phyOfPort (d: PlatformDesc) (port: int) = if port >= 0 && port < d.Ports.Length then d.Ports.[port] else NoPort
let hasPort (d: PlatformDesc) (port: int) = phyOfPort d port <> NoPort
/// Type-C ports (TC1..TCn).
let tcCount (d: PlatformDesc) = d.Ports |> Array.sumBy (function TypeC _ -> 1 | _ -> 0)
/// MMIO bases of the combo PHYs present, by enum phy.
let comboPhys (d: PlatformDesc) =
    d.Ports |> Array.choose (function Combo p -> Some p | _ -> None) |> Array.sort |> Array.map (fun p -> comboPhyBase.[p]) |> List.ofArray
