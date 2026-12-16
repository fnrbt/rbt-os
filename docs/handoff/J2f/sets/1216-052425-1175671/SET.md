# Wave set J2f/1216-052425-1175671

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:24:25
- base baseline: 7cdb892b9c2fde93
- --after: J2e B5
- files: 8 changed

## Description

J2f (after J2e, B5): Intel display on Tiger Lake (8086:9Axx, display 12, PCH TGP), the OS side of B5's TGL model. intel_platforms.fs: TGL-U/Y (INTEL_TGL_GT2_IDS = i915 tgl_uy_ids) and TGL-H (GT1 ids) records: DDI A (eDP), B on combo PHYs A/B (no DDI C), TC1..TC6 = ports D..I on Dekel PHYs (SDE bits 24..29, GMBUS pins 9..14, TRANS_CLK_SEL by port as i915 intel_ddi_enable_transcoder_clock does on display 12), TGL wells, 2 DBUF slices, DPLL0/1, icl_cdclk_table, PHY_MISC A/B, master A; tgl_combo_phy_trans_dp_hbr + tgl(_uy)_combo_phy_trans_dp_hbr2. intel_info.fs: TcFlavor (tcfTgl / tcfAdlp), mdSlotMax 8. intel_tc.fs: 6 ports; HIP_INDEX_REG1 for TC5/6; FIA1..3 with tgl_tc_phy_init's MODULAR_FIA probe; TGL flavour = tgl_tc_phy_ops: TC-cold blocked by pcode TGL_PCODE_TCCOLD (0x26, tgl_tc_cold_request: 3 tries, EXIT_FAILED check), counted and held per port connect..disconnect; live status from FIA DFLEXDPSP TC/TBT live state + SDEISR (icl_tc_phy_hpd_live_status); connect = DFLEXDPPMS ready -> DFLEXDPCSSS NOT_SAFE ownership -> pin/lanes -> DP-alt live recheck -> AUX USBC/TBT well + uC health (icl_tc_phy_connect); no TCSS_DDI_STATUS; MG_PLL_ENABLE 0x46030+4*tc; DPCLKA TC_CLK_OFF bits 21/22 for TC5/6; DDI_BUF_CTL lane stagger only (no ownership / link rate on TGL); tgl_dkl_phy_trans DP tables; adlp_tbt_to_dp_alt_switch_wa ADL-P only. Fix (both platforms): the TBT PLL config went to 0x163284/0x163288; it is TGL_DPLL_CFGCR0/1(TBT PLL) = 0x16429C/0x1642A0 (icl_dpll_write). Per-slot arrays 6 -> 8 (intel_dp/dpaux/edid, gpu_out gpuOutMax), mdAuxIo by port A..I, north TC/TBT HOTPLUG_CTL enables for 6 nibbles. Selftest 6/6 PASS (Linux strict, HWLINT 0): tgl eDP + TC5 DP-alt 2560x1440 (FIA3, HIP_INDEX_REG1), eDP + TC1 legacy HDMI 1080p, eDP + TC6 Thunderbolt 1440p; ADL regressions s-dp1080, seed-p-lap, p-tc3-tbt (TBT PLL register fix). TGL goldens and a TGL hotplug row follow as J2f.N.
 REMOVES J2:intel_tc.fs header comment lines (ADL-P-only title, "As i915 adlp_tc_phy_ops ..." and the tcHipReg/tcFia/tcPllEn one-liners) rewritten for ADL-P + TGL.

## Claims (tests)

    NAME=tgl-tc5-dp1440 EXTRA_MODEL_ARGS="--platform tgl --ext-sink dp:2560x1440 --ext-port tc5" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=tgl-tc1-hdmi1080 EXTRA_MODEL_ARGS="--platform tgl --ext-sink hdmi:1920x1080 --ext-port tc1 --tc-mode legacy" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=tgl-tc6-tbt EXTRA_MODEL_ARGS="--platform tgl --ext-sink dp:2560x1440 --ext-port tc6 --tc-mode tbt" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=s-dp1080 EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" bash fakegpu/harness/accept_modeset.sh
    NAME=seed-p-lap SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440.json EXTRA_MODEL_ARGS="--platform adl-p" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=p-tc3-tbt EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:2560x1440 --ext-port tc3 --tc-mode tbt" bash fakegpu/harness/accept_modeset.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
