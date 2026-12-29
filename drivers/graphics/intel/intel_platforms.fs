[<AutoOpen>]
module IntelPlatforms

// ============================================================================
// Platform device-info records (track J2): static data, like i915's const
// intel_display_device_info tables (see intel_info.fs for why they are
// boot-time data and bind only selects one).
//
// To add a platform: its tables + record below, a slot in mdPlatforms and
// its PCI ids in mdPlatformOf; only a genuinely new PHY needs a PHY module
// (and a case in the per-op PHY dispatch).  Generic code is not touched.
// ============================================================================

// --- data tables ---
// CDCLK (cdclk, PLL ratio) per refclk: ICL/TGL/ADL-S and ADL-P.
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdIclCdclk19 : int[] = [| 172800; 18; 192000; 20; 307200; 32; 326400; 68; 556800; 58; 652800; 68 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdIclCdclk24 : int[] = [| 180000; 15; 192000; 16; 312000; 26; 324000; 54; 552000; 46; 648000; 54 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdIclCdclk38 : int[] = [| 172800; 9; 192000; 10; 307200; 16; 326400; 34; 556800; 29; 652800; 34 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdAdlpCdclk19 : int[] = [| 172800; 27; 192000; 20; 307200; 32; 556800; 58; 652800; 68 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdAdlpCdclk24 : int[] = [| 176000; 22; 192000; 16; 312000; 26; 552000; 46; 648000; 54 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdAdlpCdclk38 : int[] = [| 179200; 14; 192000; 10; 307200; 16; 556800; 29; 652800; 34 |]

// Combo PHY buf-trans: per level (vswing sel, dcomp/cursor, ...), as
// intel_ddi_buf_trans.c icl entries.
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdTransTglDpHbr : int[] =
    [| 0xA; 0x32; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x71; 0x2F; 0; 0x10;  0x6; 0x7D; 0x2B; 0; 0x14
       0xA; 0x4C; 0x3F; 0; 0x00;  0xC; 0x73; 0x34; 0; 0x0B;  0x6; 0x7F; 0x2F; 0; 0x10;  0xC; 0x6C; 0x3C; 0; 0x03
       0x6; 0x7F; 0x35; 0; 0x0A;  0x6; 0x7F; 0x3F; 0; 0x00 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdTransAdlsDpHbr2 : int[] =
    [| 0xA; 0x35; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x63; 0x31; 0; 0x0E;  0x6; 0x7F; 0x2C; 0; 0x13
       0xA; 0x47; 0x3F; 0; 0x00;  0xC; 0x63; 0x37; 0; 0x08;  0x6; 0x73; 0x32; 0; 0x0D;  0xC; 0x58; 0x3F; 0; 0x00
       0x6; 0x7F; 0x35; 0; 0x0A;  0x6; 0x7F; 0x3F; 0; 0x00 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdTransAdlpDpHbr : int[] =
    [| 0xA; 0x35; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x71; 0x31; 0; 0x0E;  0x6; 0x7F; 0x2C; 0; 0x13
       0xA; 0x4C; 0x3F; 0; 0x00;  0xC; 0x73; 0x34; 0; 0x0B;  0x6; 0x7F; 0x2F; 0; 0x10;  0xC; 0x7C; 0x3C; 0; 0x03
       0x6; 0x7F; 0x35; 0; 0x0A;  0x6; 0x7F; 0x3F; 0; 0x00 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdTransAdlpDpHbr2 : int[] =
    [| 0xA; 0x35; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x71; 0x30; 0; 0x0F;  0x6; 0x7F; 0x2B; 0; 0x14
       0xA; 0x4C; 0x3F; 0; 0x00;  0xC; 0x73; 0x34; 0; 0x0B;  0x6; 0x7F; 0x30; 0; 0x0F;  0xC; 0x63; 0x3F; 0; 0x00
       0x6; 0x7F; 0x38; 0; 0x07;  0x6; 0x7F; 0x3F; 0; 0x00 |]
// tgl_combo_phy_trans_dp_hbr2 (TGL-H) and tgl_uy_combo_phy_trans_dp_hbr2
// (TGL-U/Y: INTEL_TGL_GT2_IDS = i915 tgl_uy_ids), used above HBR.
let mdTransTglDpHbr2 : int[] =
    [| 0xA; 0x35; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x63; 0x2F; 0; 0x10;  0x6; 0x7F; 0x2B; 0; 0x14
       0xA; 0x47; 0x3F; 0; 0x00;  0xC; 0x63; 0x34; 0; 0x0B;  0x6; 0x7F; 0x2F; 0; 0x10;  0xC; 0x61; 0x3C; 0; 0x03
       0x6; 0x7B; 0x35; 0; 0x0A;  0x6; 0x7F; 0x3F; 0; 0x00 |]
let mdTransTglUyDpHbr2 : int[] =
    [| 0xA; 0x35; 0x3F; 0; 0x00;  0xA; 0x4F; 0x36; 0; 0x09;  0xC; 0x60; 0x32; 0; 0x0D;  0xC; 0x7F; 0x2D; 0; 0x12
       0xC; 0x47; 0x3F; 0; 0x00;  0xC; 0x6F; 0x36; 0; 0x09;  0x6; 0x7D; 0x32; 0; 0x0D;  0x6; 0x60; 0x3C; 0; 0x03
       0x6; 0x7F; 0x34; 0; 0x0B;  0x6; 0x7F; 0x3F; 0; 0x00 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let mdTransHdmi : int[] =
    [| 0xA; 0x60; 0x3F; 0; 0x00;  0xB; 0x73; 0x36; 0; 0x09;  0x6; 0x7F; 0x31; 0; 0x0E;  0xB; 0x73; 0x3F; 0; 0x00
       0x6; 0x7F; 0x37; 0; 0x08;  0x6; 0x7F; 0x3F; 0; 0x00;  0x6; 0x7F; 0x35; 0; 0x0A |]

// A combo-PHY output slot.
let mdComboPort (port: int) (phy: int) (sdeBit: int) (hpdCtl: int) (hpdShift: int) (pin: int) (label: int) (transClk: int) =
    { Port = port; Phy = phy; PhyType = phyCombo; Tc = -1; SdeBit = sdeBit
      HpdCtl = hpdCtl; HpdShift = hpdShift; GmbusPin = pin; Label = label; TransClk = transClk }

// A Dekel Type-C output slot (TCn, n = tc + 1): pulse status in
// SHOTPLUG_CTL_TC nibble tc, TRANS_CLK_SEL by PHY (TCn = PHY F + n - 1).
// (intel_ddi_enable_transcoder_clock: that is display 13, value port + 3;
// display 12 selects by port, value port + 1.)
let mdDklPort (port: int) (tc: int) (sdeBit: int) (pin: int) (transClk: int) =
    { Port = port; Phy = -1; PhyType = phyDkl; Tc = tc; SdeBit = sdeBit
      HpdCtl = 1; HpdShift = 4 * tc; GmbusPin = pin; Label = tc + 1; TransClk = transClk }

// An SNPS PHY output slot (DG2): pulse status in SHOTPLUG_CTL_DDI / _TC,
// TRANS_CLK_SEL = phy + 1 (display 13: TGL_TRANS_CLK_SEL_PORT(phy)).
let mdSnpsPort (port: int) (phy: int) (sdeBit: int) (hpdCtl: int) (hpdShift: int) (pin: int) =
    { Port = port; Phy = phy; PhyType = phySnps; Tc = -1; SdeBit = sdeBit
      HpdCtl = hpdCtl; HpdShift = hpdShift; GmbusPin = pin; Label = (if port = 3 then 1 else 0); TransClk = phy + 1 }

let mdNoSquash : int[] = [| |]

// dg2_cdclk_table (38.4 MHz refclk): VCO fixed at ratio 34 (1305.6 MHz),
// frequency set by the squash waveform.
let mdDg2Cdclk38 : int[] =
    [| 163200; 34; 204000; 34; 244800; 34; 285600; 34; 326400; 34; 367200; 34; 408000; 34
       448800; 34; 489600; 34; 530400; 34; 571200; 34; 612000; 34; 652800; 34 |]
let mdDg2Squash : int[] =
    [| 0x8888; 0x9248; 0xA4A4; 0xA54A; 0xAAAA; 0xAD5A; 0xB6B6; 0xDBB6; 0xEEEE; 0xF7DE; 0xFEFE; 0xFFFE; 0xFFFF |]

// Alder Lake-S (display 12): DDI A (eDP) + DDI TC1..TC4 (= D..G) on combo
// PHYs A..E; pipe A in PW_1; 2 DBUF slices; DPLL0..3.
let mdAdlsInfo =
    { Name = "ADL-S"; DisplayVer = 12; Pipes = 4
      Ports =
        [| mdComboPort 0 0 16 0 0 1 0 1
           mdComboPort 3 1 24 1 0 9 1 4
           mdComboPort 4 2 25 1 4 10 2 5
           mdComboPort 5 3 26 1 8 11 3 6
           mdComboPort 6 4 27 1 12 12 4 7 |]
      PowerWells = pwTgl; HasTypeC = 0; TcFlavor = tcfNone
      IsDgfx = 0; HasEdp = 1; RefKHz = 0
      ComboPhys = 5; PhyMiscMask = 0x1; PhyMasterMask = 0x9
      DbufSlices = 2; DbufTracker = 8 <<< 19
      Cdclk19 = mdIclCdclk19; Cdclk24 = mdIclCdclk24; Cdclk38 = mdIclCdclk38
      CdclkSquash = mdNoSquash
      PllCount = 4; DpclkaHiPhy = 3; DpclkaMod = 3
      TransDpHbr = mdTransTglDpHbr; TransDpHbr2 = mdTransAdlsDpHbr2; TransHdmi = mdTransHdmi
      PipeChicken = 0x8080
      Feat = 0 }

// Alder Lake-P (display 13): DDI A (eDP), B on combo PHYs A, B; TC1..TC4
// (= D..G) on Dekel PHYs; per-pipe wells; 4 DBUF slices; DPLL0/1 + TC PLLs.
let mdAdlpInfo =
    { Name = "ADL-P"; DisplayVer = 13; Pipes = 4
      Ports =
        [| mdComboPort 0 0 16 0 0 1 0 1
           mdComboPort 1 1 17 0 4 2 0 2
           mdDklPort 3 0 24 9 6
           mdDklPort 4 1 25 10 7
           mdDklPort 5 2 26 11 8
           mdDklPort 6 3 27 12 9 |]
      PowerWells = pwXelpd; HasTypeC = 1; TcFlavor = tcfAdlp
      IsDgfx = 0; HasEdp = 1; RefKHz = 0
      ComboPhys = 2; PhyMiscMask = 0x3; PhyMasterMask = 0x1
      DbufSlices = 4; DbufTracker = 0
      Cdclk19 = mdAdlpCdclk19; Cdclk24 = mdAdlpCdclk24; Cdclk38 = mdAdlpCdclk38
      CdclkSquash = mdNoSquash
      PllCount = 2; DpclkaHiPhy = 99; DpclkaMod = 99
      TransDpHbr = mdTransAdlpDpHbr; TransDpHbr2 = mdTransAdlpDpHbr2; TransHdmi = mdTransHdmi
      PipeChicken = 0x40008080
      Feat = featCdclkCrawl ||| featDdbFixedSlices ||| featSagvWmZero ||| featPlaneCtlB28
             ||| featSetCtxLatency ||| featVblankStartZero ||| featPipeArbCtl ||| featMbusXelpd
             ||| featErrFatalMask ||| featWa14011508470 ||| featNorthTcHpd }

// DG2 / Arc (display 13, XE_HPD): no eDP; DDI A, B, C, D_XELPD (port 7) and
// TC1 (port 3) on SNPS PHYs A, B, C, D, F; SDE (PCH_DG2) hotplug: DDI pins
// A..D = SDE bits 16..19 in SHOTPLUG_CTL_DDI, TC1 = SDE bit 25 in
// SHOTPLUG_CTL_TC nibble 0; GMBUS pins dpa..dpd = 1..4, tc1 = 9;
// xehpd wells (= xelpd main); 4 DBUF slices; 38.4 MHz refclk; CDCLK squash,
// no crawl, no PCU CDCLK handshake.
let mdDg2Info =
    { Name = "DG2"; DisplayVer = 13; Pipes = 4
      Ports =
        [| mdSnpsPort 0 0 16 0 0 1
           mdSnpsPort 1 1 17 0 4 2
           mdSnpsPort 2 2 18 0 8 3
           mdSnpsPort 7 3 19 0 12 4
           mdSnpsPort 3 5 25 1 0 9 |]
      PowerWells = pwXelpd; HasTypeC = 0; TcFlavor = tcfNone; IsDgfx = 1; HasEdp = 0; RefKHz = 38400
      ComboPhys = 0; PhyMiscMask = 0; PhyMasterMask = 0
      DbufSlices = 4; DbufTracker = 0
      Cdclk19 = mdDg2Cdclk38; Cdclk24 = mdDg2Cdclk38; Cdclk38 = mdDg2Cdclk38; CdclkSquash = mdDg2Squash
      PllCount = 0; DpclkaHiPhy = 99; DpclkaMod = 99
      TransDpHbr = mdTransHdmi; TransDpHbr2 = mdTransHdmi; TransHdmi = mdTransHdmi
      PipeChicken = 0x40008080
      Feat = featSagvWmZero ||| featPlaneCtlB28 ||| featSetCtxLatency ||| featVblankStartZero
             ||| featPipeArbCtl ||| featMbusXelpd ||| featErrFatalMask ||| featWa14011508470
             ||| featCdclkSquash ||| featNoPcodeCdclk ||| featRawclkDg1 ||| featSnpsCal ||| featDbufDg2 }

// Tiger Lake (display 12, PCH TGP; i915 tgl_display / tgl_ports): DDI A
// (eDP), B on combo PHYs A, B (no DDI C: port_mask A|B|TC1..TC6); TC1..TC6
// (= ports D..I) on Dekel PHYs behind FIA1..3; TGL power wells (pipe A in
// PW_1); 2 DBUF slices; DPLL0/1 + TBT PLL + 6 TC PLLs; icl_cdclk_table;
// SDE hotplug: A/B = bits 16/17 (SHOTPLUG_CTL_DDI), TCn legacy = bit 23 + n
// (SHOTPLUG_CTL_TC nibble n - 1); north DE HPD for DP-alt / TBT; GMBUS pins
// 1, 2 (combo) and 9..14 (GMBUS_PIN_9_TC1_ICP..).  TGL-U/Y (GT2 ids) and
// TGL-H (GT1 ids) differ only in the combo DP HBR2 table.
let mdTglPorts () =
    [| mdComboPort 0 0 16 0 0 1 0 1
       mdComboPort 1 1 17 0 4 2 0 2
       mdDklPort 3 0 24 9 4
       mdDklPort 4 1 25 10 5
       mdDklPort 5 2 26 11 6
       mdDklPort 6 3 27 12 7
       mdDklPort 7 4 28 13 8
       mdDklPort 8 5 29 14 9 |]

let mdTglInfo (name: string) (hbr2: int[]) =
    { Name = name; DisplayVer = 12; Pipes = 4
      Ports = mdTglPorts ()
      PowerWells = pwTgl; HasTypeC = 1; TcFlavor = tcfTgl
      IsDgfx = 0; HasEdp = 1; RefKHz = 0
      ComboPhys = 2; PhyMiscMask = 0x3; PhyMasterMask = 0x1
      DbufSlices = 2; DbufTracker = 8 <<< 19
      Cdclk19 = mdIclCdclk19; Cdclk24 = mdIclCdclk24; Cdclk38 = mdIclCdclk38
      CdclkSquash = mdNoSquash
      PllCount = 2; DpclkaHiPhy = 99; DpclkaMod = 99
      TransDpHbr = mdTransTglDpHbr; TransDpHbr2 = hbr2; TransHdmi = mdTransHdmi
      PipeChicken = 0x8080
      Feat = featNorthTcHpd }

let mdTglUyInfo = mdTglInfo "TGL-U/Y" mdTransTglUyDpHbr2
let mdTglHInfo = mdTglInfo "TGL-H" mdTransTglDpHbr2

// Skylake / Kaby Lake / Coffee Lake / Comet Lake (display 9, SPT/KBP PCH):
// 3 pipes (A in PW_1, B/C in PW_2); DDI A (eDP) + B/C/D; single 892-block
// DBUF slice; fixed 24 MHz refclk; DPLL0..3 (LCPLL1/2 + WRPLL1/2);
// TRANS_CLK_SEL uses bits 31:29 = (port + 1) << 29 = ((port + 1) * 2) << 28;
// GMBUS pins: DPB=5, DPC=4, DPD=6.
[<Immutable>]
// CDCLK_CTL bits 27:26 per Linux v7.0 intel_display_regs.h:
// 0=450 MHz, 1=540 MHz, 2=337.5 MHz, 3=675 MHz (8.1 GHz VCO).
let mdSklCdclk24 : int[] = [| 337500; 2; 450000; 0; 540000; 1; 675000; 3 |]

let mdSklPort (port: int) (sdeBit: int) (pin: int) (transClk: int) =
    { Port = port; Phy = port; PhyType = phyCombo; Tc = -1; SdeBit = sdeBit
      HpdCtl = 0; HpdShift = 0; GmbusPin = pin; Label = 0; TransClk = transClk }

let mdSklInfo =
    { Name = "SKL/KBL"; DisplayVer = 9; Pipes = 3
      Ports =
        [| mdSklPort 0 24 0 0
           mdSklPort 1 21 5 4
           mdSklPort 2 22 4 6
           mdSklPort 3 23 6 8 |]
      PowerWells = pwSkl; HasTypeC = 0; TcFlavor = tcfNone
      IsDgfx = 0; HasEdp = 1; RefKHz = 24000
      ComboPhys = 0; PhyMiscMask = 0; PhyMasterMask = 0
      DbufSlices = 1; DbufTracker = 0
      Cdclk19 = mdSklCdclk24; Cdclk24 = mdSklCdclk24; Cdclk38 = mdSklCdclk24
      CdclkSquash = mdNoSquash
      PllCount = 4; DpclkaHiPhy = 99; DpclkaMod = 99
      TransDpHbr = mdTransTglDpHbr; TransDpHbr2 = mdTransTglDpHbr; TransHdmi = mdTransHdmi
      PipeChicken = 0
      Feat = featSklDpll ||| featSklDdb ||| featSklCdclk ||| featSklBufTrans }

let mdPlatforms : DispInfo[] = [| mdAdlsInfo; mdAdlpInfo; mdDg2Info; mdTglUyInfo; mdTglHInfo; mdSklInfo |]

let mdI () =
    if mdPlatIdx >= 0 && mdPlatIdx < mdPlatforms.Length then mdPlatforms.[mdPlatIdx]
    else mdPlatforms.[0]
let mdHas (f: int) = if ((mdI ()).Feat &&& f) <> 0 then 1 else 0
let mdPt (s: int) =
    let ports = (mdI ()).Ports
    if s >= 0 && s < ports.Length then ports.[s] else ports.[0]
let mdPhyType (s: int) =
    let ports = (mdI ()).Ports
    if s >= 0 && s < ports.Length then ports.[s].PhyType else 0

// Power-well layout queries.
let mdPipeAInPg1 () = if (mdI ()).PowerWells = pwTgl || (mdI ()).PowerWells = pwSkl then 1 else 0
let mdPipeWellBase () = if (mdI ()).PowerWells = pwTgl || (mdI ()).PowerWells = pwSkl then 1 else 5

// PCI id -> platform index.  (intelIsDisplay13Id: the ADL-P / RPL-P ids.)
// DG2: INTEL_DG2_G10/G11/G12_IDS (0x56xx) and ATS-M (0x56C0..0x56C2).
let mdIsDg2Id (did: int) = if (did >>> 8) &&& 0xFF = 0x56 then 1 else 0

// TGL: INTEL_TGL_GT1_IDS (0x9A60/68/70, TGL-H) and INTEL_TGL_GT2_IDS (the
// other 0x9Axx ids, TGL-U/Y = i915 tgl_uy_ids).
let mdIsTglId (did: int) = if (did >>> 8) &&& 0xFF = 0x9A then 1 else 0
let mdIsTglHId (did: int) =
    let lo = did &&& 0xFF
    if mdIsTglId did = 1 && (lo = 0x60 || lo = 0x68 || lo = 0x70) then 1 else 0

// SKL/KBL/CFL/WHL/CML (gen 9 excluding BXT/GLK).
let mdIsSklId (did: int) =
    if IntelScanout.generation did = 9 then
        let hi = (did >>> 8) &&& 0xFF
        if hi = 0x19 || hi = 0x59 || hi = 0x3E || hi = 0x9B || did = 0x87C0 || did = 0x87CA then 1 else 0
    else 0

let mdPlatformOf (did: int) =
    if mdIsDg2Id did = 1 then 2
    elif mdIsTglHId did = 1 then 4
    elif mdIsTglId did = 1 then 3
    elif intelIsDisplay13Id did = 1 then 1
    elif mdIsSklId did = 1 then 5
    else 0

let mdInfoInit (did: int) =
    mdPlatIdx <- mdPlatformOf did
    mdSklSku <- if mdIsSklId did = 1 then IntelScanout.sklSkuOf did else 0
    mdSklIsKbl <- if mdIsSklId did = 1 && IntelScanout.sklIsKblBufTrans did then 1 else 0
    putS "[MODESET] display: "
    putS (mdI ()).Name
    putS " (display "
    putd (mdI ()).DisplayVer
    putS ")\n"
