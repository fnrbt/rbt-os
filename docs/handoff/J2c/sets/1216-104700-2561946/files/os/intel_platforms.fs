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
let mdIclCdclk19 : int[] = [| 172800; 18; 192000; 20; 307200; 32; 326400; 68; 556800; 58; 652800; 68 |]
let mdIclCdclk24 : int[] = [| 180000; 15; 192000; 16; 312000; 26; 324000; 54; 552000; 46; 648000; 54 |]
let mdIclCdclk38 : int[] = [| 172800; 9; 192000; 10; 307200; 16; 326400; 34; 556800; 29; 652800; 34 |]
let mdAdlpCdclk19 : int[] = [| 172800; 27; 192000; 20; 307200; 32; 556800; 58; 652800; 68 |]
let mdAdlpCdclk24 : int[] = [| 176000; 22; 192000; 16; 312000; 26; 552000; 46; 648000; 54 |]
let mdAdlpCdclk38 : int[] = [| 179200; 14; 192000; 10; 307200; 16; 556800; 29; 652800; 34 |]

// Combo PHY buf-trans: per level (vswing sel, dcomp/cursor, ...), as
// intel_ddi_buf_trans.c icl entries.
let mdTransTglDpHbr : int[] =
    [| 0xA; 0x32; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x71; 0x2F; 0; 0x10;  0x6; 0x7D; 0x2B; 0; 0x14
       0xA; 0x4C; 0x3F; 0; 0x00;  0xC; 0x73; 0x34; 0; 0x0B;  0x6; 0x7F; 0x2F; 0; 0x10;  0xC; 0x6C; 0x3C; 0; 0x03
       0x6; 0x7F; 0x35; 0; 0x0A;  0x6; 0x7F; 0x3F; 0; 0x00 |]
let mdTransAdlsDpHbr2 : int[] =
    [| 0xA; 0x35; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x63; 0x31; 0; 0x0E;  0x6; 0x7F; 0x2C; 0; 0x13
       0xA; 0x47; 0x3F; 0; 0x00;  0xC; 0x63; 0x37; 0; 0x08;  0x6; 0x73; 0x32; 0; 0x0D;  0xC; 0x58; 0x3F; 0; 0x00
       0x6; 0x7F; 0x35; 0; 0x0A;  0x6; 0x7F; 0x3F; 0; 0x00 |]
let mdTransAdlpDpHbr : int[] =
    [| 0xA; 0x35; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x71; 0x31; 0; 0x0E;  0x6; 0x7F; 0x2C; 0; 0x13
       0xA; 0x4C; 0x3F; 0; 0x00;  0xC; 0x73; 0x34; 0; 0x0B;  0x6; 0x7F; 0x2F; 0; 0x10;  0xC; 0x7C; 0x3C; 0; 0x03
       0x6; 0x7F; 0x35; 0; 0x0A;  0x6; 0x7F; 0x3F; 0; 0x00 |]
let mdTransAdlpDpHbr2 : int[] =
    [| 0xA; 0x35; 0x3F; 0; 0x00;  0xA; 0x4F; 0x37; 0; 0x08;  0xC; 0x71; 0x30; 0; 0x0F;  0x6; 0x7F; 0x2B; 0; 0x14
       0xA; 0x4C; 0x3F; 0; 0x00;  0xC; 0x73; 0x34; 0; 0x0B;  0x6; 0x7F; 0x30; 0; 0x0F;  0xC; 0x63; 0x3F; 0; 0x00
       0x6; 0x7F; 0x38; 0; 0x07;  0x6; 0x7F; 0x3F; 0; 0x00 |]
let mdTransHdmi : int[] =
    [| 0xA; 0x60; 0x3F; 0; 0x00;  0xB; 0x73; 0x36; 0; 0x09;  0x6; 0x7F; 0x31; 0; 0x0E;  0xB; 0x73; 0x3F; 0; 0x00
       0x6; 0x7F; 0x37; 0; 0x08;  0x6; 0x7F; 0x3F; 0; 0x00;  0x6; 0x7F; 0x35; 0; 0x0A |]

// A combo-PHY output slot.
let mdComboPort (port: int) (phy: int) (sdeBit: int) (hpdCtl: int) (hpdShift: int) (pin: int) (label: int) (transClk: int) =
    { Port = port; Phy = phy; PhyType = phyCombo; Tc = -1; SdeBit = sdeBit
      HpdCtl = hpdCtl; HpdShift = hpdShift; GmbusPin = pin; Label = label; TransClk = transClk }

// A Dekel Type-C output slot (TCn, n = tc + 1): pulse status in
// SHOTPLUG_CTL_TC nibble tc, TRANS_CLK_SEL by PHY (TCn = PHY F + n - 1).
let mdDklPort (port: int) (tc: int) (sdeBit: int) (pin: int) =
    { Port = port; Phy = -1; PhyType = phyDkl; Tc = tc; SdeBit = sdeBit
      HpdCtl = 1; HpdShift = 4 * tc; GmbusPin = pin; Label = tc + 1; TransClk = port + 3 }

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
      PowerWells = pwTgl; HasTypeC = 0
      ComboPhys = 5; PhyMiscMask = 0x1; PhyMasterMask = 0x9
      DbufSlices = 2; DbufTracker = 8 <<< 19
      Cdclk19 = mdIclCdclk19; Cdclk24 = mdIclCdclk24; Cdclk38 = mdIclCdclk38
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
           mdDklPort 3 0 24 9
           mdDklPort 4 1 25 10
           mdDklPort 5 2 26 11
           mdDklPort 6 3 27 12 |]
      PowerWells = pwXelpd; HasTypeC = 1
      ComboPhys = 2; PhyMiscMask = 0x3; PhyMasterMask = 0x1
      DbufSlices = 4; DbufTracker = 0
      Cdclk19 = mdAdlpCdclk19; Cdclk24 = mdAdlpCdclk24; Cdclk38 = mdAdlpCdclk38
      PllCount = 2; DpclkaHiPhy = 99; DpclkaMod = 99
      TransDpHbr = mdTransAdlpDpHbr; TransDpHbr2 = mdTransAdlpDpHbr2; TransHdmi = mdTransHdmi
      PipeChicken = 0x40008080
      Feat = featCdclkCrawl ||| featDdbFixedSlices ||| featSagvWmZero ||| featPlaneCtlB28
             ||| featSetCtxLatency ||| featVblankStartZero ||| featPipeArbCtl ||| featMbusXelpd
             ||| featErrFatalMask ||| featWa14011508470 ||| featNorthTcHpd }

let mdPlatforms : DispInfo[] = [| mdAdlsInfo; mdAdlpInfo |]

let mdI () = mdPlatforms.[mdPlatIdx]
let mdHas (f: int) = if ((mdI ()).Feat &&& f) <> 0 then 1 else 0
let mdPt (s: int) = (mdI ()).Ports.[s]
let mdPhyType (s: int) = (mdPt s).PhyType

// Power-well layout queries.
let mdPipeAInPg1 () = if (mdI ()).PowerWells = pwTgl then 1 else 0
let mdPipeWellBase () = if (mdI ()).PowerWells = pwTgl then 1 else 5

// PCI id -> platform index.  (intelIsDisplay13Id: the ADL-P / RPL-P ids.)
let mdPlatformOf (did: int) = if intelIsDisplay13Id did = 1 then 1 else 0

let mdInfoInit (did: int) =
    mdPlatIdx <- mdPlatformOf did
    putS "[MODESET] display: "
    putS (mdI ()).Name
    putS " (display "
    putd (mdI ()).DisplayVer
    putS ")\n"
