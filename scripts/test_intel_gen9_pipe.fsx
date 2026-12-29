#load "../drivers/graphics/intel/intel_scanout.fs"
#load "IntelPipeChecks.fs"
open IntelScanout
open IntelPipeChecks

let check expected actual =
    if actual <> expected then failwithf "expected %A, got %A" expected actual
check 42 (main ())
for lanes, first, second in [1,7,0; 2,0x77,0; 4,0x77,0x77] do
    check true (dpAligned lanes first second 1)
    check false (dpAligned lanes first second 0)
    for lane in 0..lanes-1 do
        for bit in 0..2 do
            let lost = (first ||| (second <<< 8)) ^^^ (1 <<< (4*lane+bit))
            check false (dpAligned lanes (lost &&& 255) (lost >>> 8) 1)
for port in 1..3 do
    for mode in 0..3 do
        let regs = Map [0x71008, 0xC0000000; 0x61400, 0x80000000 ||| (port <<< 28) ||| (mode <<< 24) ||| 6
                        0x46144, (port + 1) <<< 29; 0x64000 + port * 256, 0x80000006
                        0x64040 + port * 256, if mode = 2 then 0x80000300 else 0]
        let route (bank:Map<int,int>) = externalRoute 1 (fun r -> bank.[r])
        check (if mode = 3 then None else Some (struct (port, mode))) (route regs)
        for addr in regs.Keys do check None (route (regs.Add(addr, -1)))
        check None (route (regs.Add(0x46144, port <<< 29)))
check -1 (externalHpd (fun _ -> -1))

// Per-port HPD debouncing & duplicate suppression (DDI B/C/D).
let mutable hpdStable = 1
let mutable hpdPending = 1
let stepHpd sample =
    let struct (ns, np, ch) = debounceHpd hpdStable hpdPending sample
    hpdStable <- ns
    hpdPending <- np
    ch
// Single-tick glitch on B is suppressed; steady-state duplicates emit 0.
check 0 (stepHpd 0)
check 1 hpdStable
check 0 (stepHpd 1)
check 1 hpdStable
check 0 (stepHpd 1)
// Out-of-range / MMIO error sample preserves stable state and requires 2 matching ticks.
check 0 (stepHpd -1)
check 1 hpdStable
check 0 (stepHpd 8)
check 1 hpdStable
check 0 (stepHpd 0)
check 1 hpdStable
check 1 (stepHpd 0)
check 0 hpdStable
check 0 (stepHpd 0)
// Bouncing unconnected port (C = bit 1) must NOT starve a real transition on B (bit 0).
hpdStable <- 1; hpdPending <- 1
check 0 (stepHpd 2) // B=0, C=1
check 1 (stepHpd 0) // B=0 (confirmed!), C=0 (still bouncing)
check 0 hpdStable
check 0 (stepHpd 3) // B=1, C=1
check 1 (stepHpd 1) // B=1 (confirmed!), C=0
check 1 hpdStable
// 10 unplug/replug cycles on B (bit 0) and D (bit 2) with zero duplicates after settling.
hpdStable <- 0; hpdPending <- 0
for bit in [0; 2] do
    let mask = 1 <<< bit
    for _ in 1..10 do
        check 0 (stepHpd mask)
        check mask (stepHpd mask)
        check 0 (stepHpd mask)
        check 0 (stepHpd 0)
        check mask (stepHpd 0)
        check 0 (stepHpd 0)
// Dual-pipe check: eDP on pipe A (0x7F008) must not prevent reading external HDMI/DP on pipe B.
let dualRegs =
    Map [0x7F008, 0xC0000000; 0x6F400, 0x82000002
         0x71008, 0xC0000000; 0x61400, 0x90000006
         0x46144, 0x40000000; 0x64100, 0x80000000; 0x64140, 0]
check (Some (struct (1, 0))) (externalRoute 1 (fun r -> dualRegs.[r]))

// EDID 1.4 color depth, PIPE_MISC / MSA_MISC 6 bpc vs 8 bpc, and dpMnBpc math.
check 6 (edidBpc 4 0x90) // EDID 1.4 digital, 6 bpc
check 8 (edidBpc 4 0xA0) // EDID 1.4 digital, 8 bpc
check 8 (edidBpc 4 0xB0) // EDID 1.4 digital, 10 bpc clamped to 8
check 8 (edidBpc 4 0x80) // EDID 1.4 digital, undefined -> 8
check 8 (edidBpc 4 0xF0) // EDID 1.4 digital, reserved -> 8
check 8 (edidBpc 3 0x80) // EDID 1.3 digital -> 8
check 0 (edidBpc 4 0x10) // analog -> 0
check 0x50 (sklPipeMisc 6 true)
check 0x40 (sklPipeMisc 6 false)
check 0x00 (sklPipeMisc 8 false)
check -1 (sklPipeMisc 10 false)
check 0x01 (sklMsaMisc 6)
check 0x21 (sklMsaMisc 8)
check -1 (sklMsaMisc 12)
let struct (dm8, dn8, lm8, ln8) = dpMn24 148500 270000 2
let struct (dm6, dn6, lm6, ln6) = dpMnBpc 148500 270000 2 6
check dn8 dn6
check lm8 lm6
check ln8 ln6
check (int (148500L * 18L * 0x800000L / (270000L * 2L * 8L))) (dm6 &&& 0xFFFFFF)
if abs (((dm8 &&& 0xFFFFFF) * 3 / 4) - (dm6 &&& 0xFFFFFF)) > 1 then failwith "dm6/dm8 ratio mismatch"

// SKL DPLL0..3 register layout, WRPLL round-trip (even + odd dividers), and bounds.
check true (checkSklDpll ())
for clk in [25175; 74250; 138500; 148500; 241500; 297000; 594000] do
    let struct (ok, c1, c2) = sklCalcWrpll clk
    check true ok
    let got = sklWrpllGetFreq c1 c2
    if abs (got - clk) > 2 then failwithf "WRPLL round-trip %d Hz -> %d Hz" clk got
check (struct (false, 0, 0)) (sklCalcWrpll 10000)
check (struct (false, 0, 0)) (sklCalcWrpll 600000)

// SKL 892-block DDB partitioning & WM encoding.
check true (checkSklDdbWm ())
// Wave 3: multi-pipe 892-block DDB partitioning (4-block aligned + 8 cursor blocks).
check true (checkSklDdbPartition ())
// Wave 3: SKL_PCODE_CDCLK_CONTROL handshake & CDCLK_CTL encoding.
check true (checkSklCdclk ())
// Wave 3: SKL pre-ICL DDI_BUF_TRANS tables, signal levels & iboost programming.
let btBank = Array.zeroCreate<int> (0x70000 / 4)
check true (checkSklBufTrans btBank)
// Exhaustive check: all valid (sku, kind, port, level) lookups match table bounds.
for sku in 0..2 do
    for kind in 0..2 do
        for port in 0..4 do
            let n = sklDdiBufTransCount sku kind port
            if kind = 2 then check 11 n
            elif kind = 0 then check 9 n
            else check (if port = 0 || port = 4 then 10 else 9) n
            for lv in 0..n-1 do
                let struct (ok, _, _, ib) = sklDdiBufTransEntry sku kind port lv
                check true ok
                check true (sklValidIboost ib)
            let struct (oob, _, _, _) = sklDdiBufTransEntry sku kind port n
            check false oob
            let struct (neg, _, _, _) = sklDdiBufTransEntry sku kind port -1
            check false neg
// Multi-pipe DDB fairness check across equal and asymmetric 1/2/3-pipe configs.
for mask, w0, w1, w2, expected in
    [ 1, 1920, 0, 0, [0, 884, 892]
      3, 1920, 1920, 0, [0, 436, 444; 444, 884, 892]
      3, 1920, 1280, 0, [0, 524, 532; 532, 884, 892]
      7, 1920, 1920, 1920, [0, 288, 296; 296, 584, 592; 592, 884, 892]
      7, 3840, 320, 320, [0, 740, 748; 748, 812, 820; 820, 884, 892] ] do
    let mutable idx = 0
    for p in 0..2 do
        if (mask &&& (1 <<< p)) <> 0 then
            let struct (ps, pe, cs, ce) = sklDdbPartition p mask w0 w1 w2
            check expected.[idx] (ps, pe, ce)
            check pe cs
            idx <- idx + 1
// Wave 4: CDCLK WA #1183 transition & rollback, KBL vs SKL DP DDI_BUF_TRANS, dual/triple-pipe modeset.
let pipeBank = Array.zeroCreate<int> (0xC8000 / 4)
check true (checkSklCdclkWa1183 pipeBank)
check true (checkKblBufTrans pipeBank)
check true (checkDualPipeModeset pipeBank)
check true (checkEdpTransAndVco ())
check true (checkDpTpAndDdiBuf ())
// Wave 6: Explicit spot-checks: Gen9/ICL per-port DP_TP_* vs TGL+ per-transcoder DP_TP_*.
check 0x64040 (sklDpTpCtlReg 0)
check 0x64140 (sklDpTpCtlReg 1)
check 0x64440 (sklDpTpCtlReg 4)
check -1 (sklDpTpCtlReg 5)
check 0x64140 (dpTpCtlReg 9 1 0)      // SKL port B on pipe A -> DP_TP_CTL_B
check 0x64144 (dpTpStatusReg 9 1 0)   // SKL port B on pipe A -> DP_TP_STATUS_B
check 0x64040 (dpTpCtlReg 9 0 1)      // SKL eDP port A on pipe B -> DP_TP_CTL_A
check 0x64044 (dpTpStatusReg 9 0 1)   // SKL eDP port A on pipe B -> DP_TP_STATUS_A
check 0x64540 (dpTpCtlReg 11 5 2)     // ICL port F still per-port
check 0x60540 (dpTpCtlReg 12 1 0)     // TGL port B on trans A -> TGL_DP_TP_CTL_A
check 0x61544 (dpTpStatusReg 12 0 1)  // TGL port A on trans B -> TGL_DP_TP_STATUS_B
check 0x63540 (dpTpCtlReg 13 6 3)     // ADL-P/DG2 trans D -> TGL_DP_TP_CTL_D
check 0x64400 (ddiBufOff 9 4)         // Gen9 DDI E
check -1 (ddiBufOff 9 5)              // Gen9 out of range
check 0x64500 (ddiBufOff 11 5)        // ICL DDI F
check 0x64700 (ddiBufOff 13 7)        // DG2 D_XELPD
check 0x64800 (ddiBufOff 12 8)        // TGL TC6
// Wave 7: Gen9 cold-start, HDMI 300 MHz cap + scrambling disable, DDI_A_4_LANES, audio guards.
check true (checkGen9Wave7Guards ())
check 24 (rawclkFreqVal 9 false false)
check ((19 <<< 16) ||| (1 <<< 11) ||| (4 <<< 26)) (rawclkFreqVal 12 false false)
check false (hasMbusInit 9)
check true (hasMbusInit 11)
check false (shouldWritePipeChicken 9)
check true (shouldWritePipeChicken 12)
check 300000 (hdmiMaxTmds 9 600000 2)
check 300000 (hdmiMaxTmds 9 0 2)
check 594000 (hdmiMaxTmds 12 600000 2)
check 0 (hdmiScrambleBits 9 true true)
check 0x11 (hdmiScrambleBits 12 true true)
check 0x80000016 (ddiBufCtrlVal 9 0 true 4 0x00000010 0 0)
check 0x80000006 (ddiBufCtrlVal 9 0 true 4 -1 0 0)
check 1 (audioPowerWellIdx 3)
check 2 (audioPowerWellIdx 1)
check 0x1234 (audioFreqCntrlVal 9 0x1234)
check audFreqGen12Val (audioFreqCntrlVal 12 0x1234)
check false (audioHasPinBufCtl 9)
check true (audioHasPinBufCtl 12)
// Wave 8: CNP/CMP PCH rawclk & GMBUS pins, DDI_A_4_LANES max-lanes & iboost mirror, Gen9 HDMI audio N/CTS.
check true (checkGen9Wave8 pipeBank)
check true (pchIsCnp 0xA305)
check true (pchIsCnp 0x9D84)
check true (pchIsCnp 0x0284)
check true (pchIsCnp 0x0685)
check false (pchIsCnp 0xA381) // CMP-V is PCH_SPT compatible
check false (pchIsCnp 0xA14E)
check ((19 <<< 16) ||| (4 <<< 26)) (rawclkFreqValPch 9 true false false)
check (24 <<< 16) (rawclkFreqValPch 9 true false true)
check 24 (rawclkFreqValPch 9 false false false)
check 1 (sklGmbusPin true 1)
check 5 (sklGmbusPin false 1)
check 4 (sklDdiAPortMaxLanes 9 0 0x80000012)
check 2 (sklDdiAPortMaxLanes 9 0 0x80000002)
check 10 (hdmiAudioClockIdx 296703)
check 11 (hdmiAudioClockIdx 297000)
check 5824 (hdmiAudioN 48000 296703)
check 5120 (hdmiAudioN 48000 297000)
check 4459 (hdmiAudioN 44100 296703)
check 4704 (hdmiAudioN 44100 297000)
check 5824 (hdmiAudioN 32000 296703)
check 3072 (hdmiAudioN 32000 297000)
check 0 (hdmiAudioN 48000 148500)
check false (audioFreqCntrlShouldCapture 9 0x00000001 3)
check true (audioFreqCntrlShouldCapture 9 0x00000005 3)
// Wave 9: PCH rawclk Hz + backlight PWM period helper, pwSkl pipe A audio PW_2 ensure,
// and high-sample-rate HDMI audio N scaling (88.2/96/176.4/192 kHz) with exact CTS.
check true (checkGen9Wave9 ())
check 24000000 (rawclkHzPch 9 false false false)
check 19200000 (rawclkHzPch 9 true false false)
check 24000000 (rawclkHzPch 9 true false true)
check false (rawclkIs24FromStrap 9 true false 0)
check true (rawclkIs24FromStrap 9 true false (1 <<< 8))
check true (rawclkIs24FromStrap 9 false false 0)
check 96000 (backlightPwmPeriod 19200000 200)
check 120000 (backlightPwmPeriod 24000000 200)
check 120000 (backlightPwmPeriod 24000000 0)
check 96000 (backlightPwmPeriod 19200000 -10)
check true (audioNeedsPowerWell 3 0)
check false (audioNeedsPowerWell 3 1)
check false (audioNeedsPowerWell 3 2)
check false (audioNeedsPowerWell 1 0)
check 9408 (hdmiAudioN 88200 297000)
check 10240 (hdmiAudioN 96000 297000)
check 18816 (hdmiAudioN 176400 297000)
check 20480 (hdmiAudioN 192000 297000)
check 8918 (hdmiAudioN 88200 296703)
check 11648 (hdmiAudioN 96000 296703)
check 17836 (hdmiAudioN 176400 296703)
check 23296 (hdmiAudioN 192000 296703)
for rate, expectCts in [ 88200, 247500; 96000, 247500; 176400, 247500; 192000, 247500 ] do
    let n = hdmiAudioN rate 297000
    check (128L * int64 rate * int64 expectCts) (297000L * 1000L * int64 n)
for rate, expectCts in [ 88200, 234375; 96000, 281250; 176400, 234375; 192000, 281250 ] do
    let n = hdmiAudioN rate 296703
    check (128L * int64 rate * int64 expectCts * 1001L) (297000L * 1000000L * int64 n)
// Wave 10: SPT/KBP vs CNP+/BXT/Gen11+ backlight register layout + packed CTL2,
// pwSkl audio power-well readiness, DP AUD_M_CTS_ENABLE/Maud/Naud, and 30/36 bpp auto-N fallback.
check true (checkGen9Wave10 ())
check blcLayoutSptPch (backlightLayout 9 false)
check blcLayoutBxt (backlightLayout 9 true)
check blcLayoutBxt (backlightLayout 12 false)
check blcLayoutBxt (backlightLayoutOf 0x3184 9 false)
check blcLayoutSptPch (backlightLayoutOf 0x5916 9 false)
check 16 (sptBacklightIncrement 1)
check 128 (sptBacklightIncrement 0)
check 7500 (sptBacklightPwmPeriod 24000000 200 16)
check 938 (sptBacklightPwmPeriod 24000000 200 128)
check ((7500 <<< 16) ||| 3750) (sptBacklightCtl2Val 7500 3750)
check false (audioWellReady 0x00000001 3)
check true (audioWellReady 0x00000005 3)
check false (audioWellReady -1 1)
check 4971 (dpAudioMaud 48000 162000 dpAudioNaudDefault)
check 2983 (dpAudioMaud 48000 270000 dpAudioNaudDefault)
check 1491 (dpAudioMaud 48000 540000 dpAudioNaudDefault)
check (1 <<< 21) (dpAudioMCtsVal ((1 <<< 20) ||| 0x12345))
check ((1 <<< 21) ||| (1 <<< 20) ||| 2983) (dpAudioMCtsValWithMaud 0 2983)
check 0 (hdmiAudioMCtsVal ((1 <<< 21) ||| (1 <<< 20)))
check ((1 <<< 29) ||| (1 <<< 28)) (audioOffCfgVal (1 <<< 20) true)
for tmds in [ 185625; 222750; 371250; 445500 ] do
    check 0 (hdmiAudioN 48000 tmds)
// Wave 11: pwSkl PW_2 refcount/release hygiene, DP link-rate validity & opt-in Maud/Naud encoding.
check true (checkGen9Wave11 ())
check 2 (audioPowerRefNext (audioPowerRefNext 0 1) 1)
check 1 (audioPowerRefNext 2 -1)
check 0 (audioPowerRefNext 0 -1)
check 0 (audioPowerRefNext 5 0)
check true (audioShouldReleaseWell 3 true 0 0 false)
check false (audioShouldReleaseWell 3 true 1 0 false)
check false (audioShouldReleaseWell 3 true 0 1 false)
check false (audioShouldReleaseWell 3 true 0 0 true)
check -1 (audioWellDisableVal -1 3)
check 0x00000005 (audioWellDisableVal 0x0000000D 3)
check true (isValidDpAudioLinkRate 270000)
check true (isValidDpAudioLinkRate 432000)
check false (isValidDpAudioLinkRate 148500)
check (struct (1 <<< 29, 1 <<< 21, 0, 0)) (dpAudioRegVals 0 0x12345 48000 270000 false)
check (struct (dpAudioCfgValWithNaud 0 32768, dpAudioMCtsValWithMaud 0 2983, 2983, 32768))
      (dpAudioRegVals 0 0 48000 270000 true)
check (struct (1 <<< 29, 1 <<< 21, 0, 0)) (dpAudioRegVals 0 0x12345 0 270000 true)
// Wave 12: pipe B/C disable PW_2 release, VBT Block 43 method->type gating, DP audio retrain sync.
check true (checkGen9Wave12 ())
check true (dpAudioNeedsLinkUpdate true true 540000 270000)
check false (dpAudioNeedsLinkUpdate true true 270000 270000)
check false (dpAudioNeedsLinkUpdate false true 540000 270000)
check false (dpAudioNeedsLinkUpdate true false 540000 270000)
check false (dpAudioNeedsLinkUpdate true true 270000 0)
check true (audioShouldReleaseWell 3 true 0 0 false)
check false (audioShouldReleaseWell 3 true 0 0 true)
// Wave 13: eDP AUX/DPCD backlight helpers + mock-MMIO mdDisable PW_2 release,
// WellOwned timeout rollback, and mdAudioSyncDpLink DP retrain register checks.
check true (checkGen9Wave13 ())
check (struct (true, true, true, 0xFFFF)) (edpAuxBlcDecodeCaps 0x05 0x06 0x00 0x00)
check (struct (true, false, false, 0xFF)) (edpAuxBlcDecodeCaps 0x01 0x02 0x00 0x00)
check (struct (false, false, false, 0)) (edpAuxBlcDecodeCaps 0x05 0x06 -1 0x00)
check 0x12 (edpAuxBlcModeVal 0x10 true)
check -1 (edpAuxBlcModeVal -1 true)
check 0x11 (edpAuxBlcDisplayCtlVal 0x10 true)
check 0x10 (edpAuxBlcDisplayCtlVal 0x11 false)
check -1 (edpAuxBlcDisplayCtlVal -1 false)
check (struct (0x80, 0x00, 2)) (edpAuxBlcEncodeBrightness 0x8000 true)
check (struct (0x80, 0x00, 1)) (edpAuxBlcEncodeBrightness 0x80 false)
check 0xFFFF (edpAuxBlcDecodeBrightness 0xFF 0xFF true)
check -1 (edpAuxBlcDecodeBrightness 0x80 -1 true)
check 50 (edpAuxBlcPctFromLevel (edpAuxBlcLevelFromPct 50 true) true)
check 50 (edpAuxBlcPctFromLevel (edpAuxBlcLevelFromPct 50 false) false)
// Wave 5: CFL/WHL/CML ULT/ULX/H/S PCI IDs map to the right KBL DP DDI_BUF_TRANS tables.
for did, expectSku, expectT2Lv7 in
    [ 0x3EA0, 1, 0x4F   // WHL-U GT2
      0x3EA9, 1, 0x4F   // CFL-U GT2
      0x9B41, 1, 0x4F   // CML-U GT2
      0x9BAA, 1, 0x4F   // CML-U GT1
      0x87CA, 2, 0x4C   // AML-CFL-Y
      0x3E9B, 0, 0x97   // CFL-H GT2
      0x9BC5, 0, 0x97   // CML-S GT2
      0x5917, 0, 0x97   // KBL Mobile GT2 (fallback H/S per Linux pciids.h)
    ] do
    check true (sklIsKblBufTrans did)
    check expectSku (sklSkuOf did)
    let struct (ok, _, t2, _) = sklDdiBufTransEntryFor (sklIsKblBufTrans did) (sklSkuOf did) 0 1 7
    check true ok
    check expectT2Lv7 t2
// Wave 5: DPLL_CTRL1 rate code round-trip with sklDpll0LinkRate / sklDpll0VcoOfRate.
for vco in [sklCdclkVco8100; sklCdclkVco8640] do
    let rate = sklDpll0LinkRate vco
    let ctrl1 = sklDpllCtrl1Dp 0 rate false
    check vco (sklDpll0VcoOfRate ((ctrl1 >>> 1) &&& 7))
// Cross-check KBL vs SKL DP table entries across all 3 SKUs (9 entries each) and voltage levels.
for vco, clk, volt in [sklCdclkVco8100, 337500, 0; sklCdclkVco8100, 450000, 1; sklCdclkVco8100, 540000, 2; sklCdclkVco8100, 675000, 3
                       sklCdclkVco8640, 308571, 0; sklCdclkVco8640, 432000, 1; sklCdclkVco8640, 540000, 2; sklCdclkVco8640, 617143, 3] do
    check volt (sklCdclkVoltageLevelVco vco clk)
check -1 (sklCdclkVoltageLevelVco sklCdclkVco8100 308571)
check -1 (sklCdclkVoltageLevelVco sklCdclkVco8640 675000)
check 162000 (sklDpll0LinkRate sklCdclkVco8100)
check 216000 (sklDpll0LinkRate sklCdclkVco8640)
check 0 (sklDpll0LinkRate 0)
for sku in 0..2 do
    let mutable diffs = 0
    for lv in 0..8 do
        let a = sklDdiBufTransEntryFor false sku 0 1 lv
        let b = sklDdiBufTransEntryFor true sku 0 1 lv
        if a <> b then diffs <- diffs + 1
    if diffs = 0 then failwithf "expected KBL vs SKL DP diffs for sku %d" sku
printfn "PASS: 92 Gen9 idle-pipe start/fault cases, 6/8 bpc+dither, SKL DPLL/WRPLL, 892-block DDB/WM + multi-pipe align, CDCLK WA#1183 & rollback, 8.64 GHz VCO decode, TRANSCODER_EDP dispatch, DP_TP_CTL/STATUS & DDI_BUF_CTL dispatch, Gen9 cold-start/HDMI/DDI_A_4_LANES/audio guards, Wave 8 CNP/CMP PCH rawclk+GMBUS, DDI_A_4_LANES max-lanes+iboost mirror, HDMI audio N/CTS+AUD_CFG+AUD_FREQ_CNTRL capture gating, Wave 9 backlight rawclk PWM period, pwSkl pipe A audio PW_2 ensure, high-rate HDMI audio N scaling (88.2/96/176.4/192 kHz)+exact CTS, Wave 10 SPT/KBP vs CNP+/BXT backlight layout+CTL2, pwSkl audio well readiness, DP AUD_M_CTS_ENABLE/Maud/Naud, 30/36 bpp auto-N fallback, Wave 11 pwSkl PW_2 refcount/release hygiene, VBT Block 43 bounds & controller/polarity, DP link-rate & opt-in Maud/Naud, Wave 12 pipe B/C PW_2 release, VBT method->type eDP AUX gating, DP audio retrain sync, Wave 13 eDP AUX/DPCD backlight+mock-MMIO mdDisable PW_2/WellOwned timeout/mdAudioSyncDpLink, Wave 14 eDP AUX PWM freq/dynamic/vblank/hybrid+mock-MMIO adAcquireWell fuse-PG rollback/mdAudioOff PW_2 off log, Wave 15 mdEdpAuxBlcOnEx/vblankSync opt-in/hybrid off/dynamic cap/0x724 rollback+mock-MMIO adPowerGet/adPowerPut pwSkl & Gen12+, Wave 16 mock-MMIO adInitOnce AUD_TS_CDCLK_M/N & adRequest disconnect WellOwned symmetry + BIOS 0x721[3]/0x728 preservation & alreadyDpcd/alreadyOn parity, Wave 17 runtime adOnCdclkChange AUD_TS_CDCLK_M/N hook + edpAuxBlcBiosFreqAction & alreadyDpcd/alreadyOn pct<0 vbtBlcHz/vblankSync parity, Wave 18 mdEdpAuxBlcApplyFreq + intelAuxBlcInitEx vblankSync parity + mock-MMIO DP fallback mdEnsureCdclkAudio & displayVer>=13 adOnCdclkChange power-well guard, Wave 19 mock-MMIO adPowerGet deferred AUD_TS_CDCLK_M/N sync + mock-DPCD mdEdpAuxBlcResolveFreq parity, Wave 20 mock-MMIO single regPwrCtl read/audioShouldSyncTsCdclk + intelAuxBlcResolveFreq parity, Wave 21 edpAuxBlcProgramFreq PWMGEN rollback parity + intelAuxBlcInitEx port/status propagation, Wave 22 mock-AUX 1-byte read NACK fail-fast/DEFER retry & err=5 handling, Wave 23 shared dpAuxClassifyReply & 256-code edpAuxXfer/mdAuxXferMin parity, Wave 24 shared dpAuxDecodeCtlStatus & mdAuxEdidBlock short-ACK/DEFER/NACK regression, Wave 25 DP AUX/DPCD/I2C/EDID bounds guards & DPCD ACK clamping & GMBUS seg-timeout/wait-phase fail-closed & CTA-861/DisplayID bounds, Wave 26 DPCD/link-training fail-closed & GMBUS/mdEdidAt bounds & HDMI SCDC wait-phase fix & CDCLK/PHY MMIO -1 guards & EDID sync-order/bounds, Wave 27 PLL/WRPLL/clock-mux/combo-levels & TC/Dekel & SNPS 64-bit port-clock/MMIO -1 & VBT parser bounds & HPD MMIO -1 guards, Wave 28 mdWait/mdRmw/mdPcode/PHY/CDCLK/DBUF & audio CTA/ELD/slot & modeset bounds/div-zero/MMIO -1 guards, Wave 29 intel_scanout/intel_platforms bounds/div-zero/int64-overflow/MMIO -1 guards, Wave 30 dpMnBpc/dpAudioMaud/sklWmBlocks overflow & oversubscription, sklTrans*/sklBalanceLegShift/ddiBufCtrlVal bounds, sklIdleLink -1, disp CDCLK/DBUF/PHY/refclk, modeset DDB/WM/linetime div-zero & mdPt bounds, Wave 31 sklWrpllGetFreq -1, TC/Dekel bounds & tcRmw/tcDpMode -1 & tcCalcPll int64 & lock gate, PLL mdDpclkaShift/mdSetLevelsCombo -1, HPD mdAdoptPipe/mdAdoptFirmware -1 & int64 M/N & tc=-1, DP lanes=0 non-loop & mdAdjust clamp, GMBUS/VBT overflow & signed RVDA/RVDS, EDID/audio/disp/modeset bounds, CFL/WHL/CML SKUs, SKL/KBL DDI_BUF_TRANS, dual/triple-pipe modeset, routes, MST rejection, lane faults and HPD debounce"

if fsi.CommandLineArgs.Length > 1 then
    let mutable mn = 0
    let mutable timings = 0
    for line in System.IO.File.ReadLines(fsi.CommandLineArgs.[1]) do
        let parts = line.Split(' ')
        let value i = int parts.[i]
        match parts.[0] with
        | "mn" ->
            let read = function 0x6C05C | 0x6C060 -> 1 | 0x6C058 -> value 1 | r -> failwithf "read %x" r
            check (value 2) (sklDpClock 0 read)
            check (struct (value 5 ||| (63 <<< 25), value 6, value 7, value 8)) (dpMn24 (value 3) (value 2) (value 4))
            mn <- mn + 1
        | "timing" ->
            let bank = Array.zeroCreate<int> (0xC8000 / 4)
            check true (checkPipe bank (value 1) 0)
            check 9 parts.Length
            for pair in parts.[2..] do
                let r = pair.Split(':') |> Array.map (fun v -> System.Convert.ToInt32(v, 16))
                check r.[1] bank.[r.[0] / 4]
            timings <- timings + 1
        | other -> failwithf "unexpected trace %s" other
    if mn = 0 then failwith "missing i915 M/N traces"
    check 4 timings
    printfn "PASS: %d Linux i915 DPLL/MN vectors and %d transcoder timing traces" mn timings
