#load "../drivers/graphics/intel/intel_scanout.fs"
open IntelScanout

let check expected actual =
    if expected <> actual then failwithf "expected %A, got %A" expected actual

for did, pch in [0x1916, 0x9D48; 0x5916, 0xA152; 0x591B, 0xA281] do
    check 2 (pchPwm did pch)
for did, pch in [0x0A16, 0x9C43; 0x0412, 0x8C50; 0x1616, 0x9CC3; 0x1626, 0x8C97] do
    check 1 (pchPwm did pch)
for did, pch in [0x5916, 0x9D84; 0x1916, 0xFFFF; 0x3185, 0x9D48; 0x5A85, 0xA152; 0x191F, 0xA152; 0x9A49, 0xA281] do
    check 0 (pchPwm did pch)
for did, pch in [0x0166, 0x9C43; 0x0166, 0x1E55; 0x1616, 0x9D48; 0x1916, 0x9C43] do
    check 0 (pchPwm did pch)

// Synthetic SPT register bank, not a dump from a laptop. The hardware
// target is the HD 520 / 1080p ThinkPad T460 20FN002JUS.
let registers =
    [0x7F008, 0xC0000000; 0x6F400, 0x82005006; 0x64000, 0x80000006; 0x64040, 0x80040300
     0xC7200, 0x80000008; 0xC7204, 7; 0xC8250, 0xA0000000; 0xC8254, 0x03E801F4
     0xC2000, 0x81; 0x48250, 0]
let bank = dict registers
let read addr = bank.[addr]
let replace reg value addr = if addr = reg then value else read addr
let forbidden reg value = failwithf "unexpected write %x <- %x" reg value
let noWait us = failwithf "unexpected wait %d" us
let adopt pipe read =
    match readPchPanel 2 pipe read with
    | Some (struct (panel, pct)) -> panel, pct
    | None -> failwithf "rejected pipe %d" pipe

for pipe, source in [0,0; 0,4; 1,5; 2,6] do
    for width in [0; 2; 6] do
        let route addr =
            if addr = 0x64000 then 0x80000000 ||| width
            else replace 0x6F400 (0x82000000 ||| (source <<< 12) ||| width) addr
        check 50 (adopt pipe route |> snd)
        check None (readPchPanel 2 ((pipe + 1) % 3) route)

let rejected =
    [0x7F008, 0x80000000; 0x6F400, 0x83005006; 0x6F400, 0x80005006
     0x6F400, 0x02005006; 0x6F400, 0x92005006; 0x6F400, 0x82005002
     0x64000, 0x80000086; 0x64000, 0; 0x64040, 0; 0x64040, 0x88000300
     0x64040, 0x80000200; 0x64040, 0x80000380; 0x48250, 0x80000000
     0xC7200, 0x90000008; 0xC7200, 0x80000009; 0xC7200, 0x88000008
     0xC7204, 3; 0xC7204, 4; 0xC8250, 0; 0xC8254, 0; 0xC8254, 0x03E803E9
     0xC8254, 0x03E80000]
let panel, _ = adopt 1 read
let threeLanes addr = if addr = 0x64000 then 0x80000004 else replace 0x6F400 0x82005004 addr
check None (readPchPanel 2 1 threeLanes)
check false (setPchPanel panel 75 threeLanes forbidden noWait)
for reg, value in rejected @ (registers |> List.map (fun (r, _) -> r, -1)) do
    let invalid = replace reg value
    check None (readPchPanel 2 1 invalid)
    check false (setPchPanel panel 75 invalid forbidden noWait)
// Valid in isolation but no longer the configuration we adopted.
for reg, value in [0xC8254, 0x03E701F4; 0xC8250, 0x80000000; 0xC2000, 0; 0xC7204, 5; 0x6F400, 0x82025006] do
    let changed = replace reg value
    check 50 (adopt 1 changed |> snd)
    check false (setPchPanel panel 0 changed forbidden noWait)
    check false (setPchPanel panel 75 changed forbidden noWait)
for pct in [-1; 101] do check false (setPchPanel panel pct read forbidden noWait)
check true (setPchPanel panel 50 read forbidden noWait)
check false (setPchPanel panel 0 (replace 0xC720C -1) forbidden noWait)

// HSW/BDW with the CPU PWM muxed out, and SOUTH_CHICKEN2[5].
let lpt addr =
    if addr = 0xC2004 then 32
    elif addr = 0xC2000 then failwith "SPT granularity on LPT"
    else replace 0xC8250 0xE0000000 addr
let lptPanel, lptPct =
    match readPchPanel 1 1 lpt with
    | Some (struct (p, pct)) -> p, pct
    | None -> failwith "LPT PCH override rejected"
check 50 lptPct
for addr, value in [0xC8250, 0xA0000000; 0x48250, 0x80000000; 0xC2004, -1] do
    check None (readPchPanel 1 1 (fun r -> if r = addr then value else lpt r))
check false (setPchPanel lptPanel 25 (fun r -> if r = 0xC2004 then 0 else lpt r) forbidden noWait)
let mutable duty = lpt 0xC8254
check true (setPchPanel lptPanel 25 (fun r -> if r = 0xC8254 then duty else lpt r)
                (fun r v -> check 0xC8254 r; duty <- v) noWait)
check 0x03E800FA duty

// Only the panel gate and PWM duty may change. Track posting reads of
// PP_CONTROL, along with the delays, for comparison with Linux.
let cycle power pwm onDelay offDelay pct =
    let regs = System.Collections.Generic.Dictionary<int,int>(bank)
    regs.[0xC7204] <- power
    regs.[0xC8254] <- pwm
    regs.[0xC7208] <- onDelay
    regs.[0xC720C] <- offDelay
    let events = ResizeArray<string>()
    let mutable posting = false
    let current addr =
        if posting then
            check 0xC7204 addr
            events.Add "post"
            posting <- false
        regs.[addr]
    let write addr value =
        match addr with
        | 0xC7204 ->
            check 4 (value ^^^ regs.[addr])
            posting <- true
        | 0xC8254 -> check (pwm &&& 0xFFFF0000) (value &&& 0xFFFF0000)
        | _ -> forbidden addr value
        events.Add(sprintf "%08x:%08x" addr value)
        regs.[addr] <- value
    let delay us = events.Add(sprintf "wait:%d" us)
    let p, _ = adopt 1 current
    check true (setPchPanel p 0 current write delay)
    check (power &&& ~~~4) (current 0xC7204)
    check pwm (current 0xC8254)
    check true (setPchPanel p 0 current forbidden noWait)
    check true (setPchPanel p pct current write delay)
    check power (current 0xC7204)
    check true (setPchPanel p pct current forbidden noWait)
    String.concat " " events

// Duty 502/1000 rounds to 50%. Restore 502, not 500. T8=101 and T9=0.
check "000c7204:00000003 post wait:50000 wait:11000 000c7204:00000007 post"
      (cycle 7 0x03E801F6 0x10065 0x10000 50)
check "000c7204:0000000b post wait:1000 000c8254:c3503c8c wait:50000 000c7204:0000000f post"
      (cycle 15 0xC35061A8 0 1 31)

// A dropped write must not advance ownership. A route lost during T8 must
// not be ungated, even when the new PWM value was posted successfully.
let faulty = System.Collections.Generic.Dictionary<int,int>(bank)
faulty.[0xC720C] <- 1
faulty.[0xC7208] <- -1
let peek addr = faulty.[addr]
let poke addr value = faulty.[addr] <- value
let dropped _ _ = ()
check false (setPchPanel panel 75 peek dropped noWait)
check false (setPchPanel panel 0 peek forbidden noWait)
faulty.[0xC7208] <- 111
check false (setPchPanel panel 0 peek dropped noWait)
check true (setPchPanel panel 0 peek poke (check 1000))
faulty.[0xC7208] <- -1
check false (setPchPanel panel 75 peek forbidden noWait)
faulty.[0xC7208] <- 111
check false (setPchPanel panel 50 peek dropped (check 12000))
check false (setPchPanel panel 75 peek poke (fun us -> check 12000 us; poke 0x64040 0))
check 3 (peek 0xC7204)
check 750 (peek 0xC8254 &&& 0xFFFF)
poke 0x64040 (read 0x64040)
check true (setPchPanel panel 75 peek poke (check 12000))
check 7 (peek 0xC7204)

// Scalar PCH panel API (zero heap pointer in module mutables): 20 blank/restore
// cycles plus 100/50/10/50/100% ramp, verifying T9 after gate-off, T8 before
// gate-on, and exact preservation of fractional firmware PWM duty (502/1000).
let scalarRegs = System.Collections.Generic.Dictionary<int,int>(bank)
scalarRegs.[0xC7204] <- 7
scalarRegs.[0xC8254] <- 0x03E801F6
scalarRegs.[0xC7208] <- 0x10065 // T8 = 101 -> 11 ms
scalarRegs.[0xC720C] <- 0x10000 // T9 = 0 -> 50 ms fallback
let sRead addr = scalarRegs.[addr]
let sWrite addr value = scalarRegs.[addr] <- value
let struct (sOk, sDdi, sPower, sCtl, sInc, sPeriod, sPct) = readPchPanelFields 2 1 sRead
check true sOk
check 50 sPct
let mutable sGated = false
let sStep pct expectWaits =
    let waits = ResizeArray<int>()
    let struct (ok, nextGated) =
        setPchPanelState 2 1 sDdi sPower sCtl sInc sPeriod sGated pct sRead sWrite waits.Add
    check true ok
    sGated <- nextGated
    check expectWaits (Seq.toList waits)
for _ in 1..20 do
    sStep 0 [50000]
    check 3 (sRead 0xC7204)
    check 0x03E801F6 (sRead 0xC8254)
    sStep 0 []
    sStep 50 [11000]
    check 7 (sRead 0xC7204)
    check 0x03E801F6 (sRead 0xC8254)
    sStep 50 []
for pct, expectedDuty in [100, 1000; 50, 500; 10, 100; 50, 500; 100, 1000] do
    sStep pct []
    check expectedDuty (sRead 0xC8254 &&& 0xFFFF)
// Failed scalar transitions must not advance gated state.
let struct (badOk, _, _, _, _, _, _) = readPchPanelFields 2 1 (replace 0xC8250 0)
check false badOk
let struct (dropOffOk, dropOffGated) =
    setPchPanelState 2 1 sDdi sPower sCtl sInc sPeriod false 0 sRead dropped noWait
check false dropOffOk
check false dropOffGated
let struct (dropOnOk, dropOnGated) =
    setPchPanelState 2 1 sDdi sPower sCtl sInc sPeriod true 50
                     (fun r -> if r = 0xC7204 then 3 else sRead r) dropped (fun _ -> ())
check false dropOnOk
check true dropOnGated
// T460 FHD panels frequently advertise EDID 1.4 6 bpc (inputDef 0x90).
// Verify bpc decode and SKL PIPE_MISC / MSA_MISC encoding for 6 bpc + spatial dithering.
check 6 (edidBpc 4 0x90)
check 0x50 (sklPipeMisc 6 true)
check 0x01 (sklMsaMisc 6)
check 8 (edidBpc 4 0xA0)
check 0x00 (sklPipeMisc 8 false)
check 0x21 (sklMsaMisc 8)
check 0 (edidBpc 4 0x10)
// Wave 4: cold-core SKL CDCLK WA #1183 bring-up sequence + KBL-U vs SKL-U eDP/DP table check.
let coldRegs = System.Collections.Generic.Dictionary<int,int>()
coldRegs.[sklRegCdclkCtl] <- 0x00100000
coldRegs.[sklRegDpllCtrl1] <- 0
coldRegs.[sklRegLcpll1Ctl] <- 0
let coldEvents = ResizeArray<string>()
let coldRead r = coldRegs.[r]
let coldWrite r v =
    coldEvents.Add(sprintf "%x:%x" r v)
    coldRegs.[r] <- v
let coldPcode cmd data =
    coldEvents.Add(sprintf "pc:%d:%d" cmd data)
    if cmd = sklPcodeCdclkControl && data = sklCdclkPrepareForChange then sklCdclkReadyForChange
    elif cmd = sklPcodeCdclkControl then data
    else -1
let coldDelay _ =
    let l = coldRegs.[sklRegLcpll1Ctl]
    if (l &&& sklLcpllPllEnable) <> 0 then coldRegs.[sklRegLcpll1Ctl] <- l ||| sklLcpllPllLock
let struct (coldOk, coldVolt) = sklSetCdclk 0 450000 coldRead coldWrite coldPcode coldDelay
check true coldOk
check 1 coldVolt
check 0 (coldRegs.[sklRegCdclkCtl] &&& sklCdclkDivmuxCdOverride)
check (sklCdclkCtlVal sklCdclkVco8100 450000) (coldRegs.[sklRegCdclkCtl] &&& sklCdclkCtlMask)
check (sklLcpllPllEnable ||| sklLcpllPllLock) coldRegs.[sklRegLcpll1Ctl]
check ["pc:7:3"; "46000:100382"; "46000:180382"; "6c058:5"; "46010:80000000"; "46000:180000"; "46000:180382"; "46000:100382"; "pc:7:1"]
      (Seq.toList coldEvents)
// Verify KBL-U shares eDP table with SKL-U while using distinct DP entries (iboost = 3 at level 2).
check (sklDdiBufTransEntryFor false 1 1 0 9) (sklDdiBufTransEntryFor true 1 1 0 9)
let struct (_, _, _, sklIb2) = sklDdiBufTransEntryFor false 1 0 1 2
let struct (_, _, _, kblIb2) = sklDdiBufTransEntryFor true 1 0 1 2
check 1 sklIb2
check 3 kblIb2
// Wave 5: KBL/CFL/CML 8.64 GHz VCO detection (DPLL_CTRL1 LINK_RATE_1080/2160) -> 8.1 GHz transition.
let kblRegs = System.Collections.Generic.Dictionary<int,int>()
kblRegs.[sklRegDpllCtrl1] <- sklDpllCtrl1Dp 0 216000 false
kblRegs.[sklRegLcpll1Ctl] <- sklLcpllPllEnable ||| sklLcpllPllLock
kblRegs.[sklRegCdclkCtl] <- sklCdclkCtlVal sklCdclkVco8640 617143
let detectedVco = sklDpll0VcoOfRate ((kblRegs.[sklRegDpllCtrl1] >>> 1) &&& 7)
let detectedCdclk = sklCdclkFromSel detectedVco ((kblRegs.[sklRegCdclkCtl] >>> 26) &&& 3)
check sklCdclkVco8640 detectedVco
check 617143 detectedCdclk
check 3 (sklCdclkVoltageLevelVco detectedVco detectedCdclk)
let kblRead r = kblRegs.[r]
let kblWrite r v = kblRegs.[r] <- v
let kblPcode cmd data =
    if cmd = sklPcodeCdclkControl && data = sklCdclkPrepareForChange then sklCdclkReadyForChange
    elif cmd = sklPcodeCdclkControl then data
    else -1
let kblDelay _ =
    let l = kblRegs.[sklRegLcpll1Ctl]
    if (l &&& sklLcpllPllEnable) <> 0 then kblRegs.[sklRegLcpll1Ctl] <- l ||| sklLcpllPllLock
    else kblRegs.[sklRegLcpll1Ctl] <- l &&& ~~~sklLcpllPllLock
let struct (kblOk, kblVolt) = sklSetCdclk detectedVco 450000 kblRead kblWrite kblPcode kblDelay
check true kblOk
check 1 kblVolt
check sklCdclkVco8100 (sklDpll0VcoOfRate ((kblRegs.[sklRegDpllCtrl1] >>> 1) &&& 7))
check 450000 (sklCdclkFromSel sklCdclkVco8100 ((kblRegs.[sklRegCdclkCtl] >>> 26) &&& 3))
// Verify TRANSCODER_EDP pipe decode & register targeting + WHL/CFL/CML ULT SKU IDs.
check 0 (sklEdpTransPipe 0x82000002)
check 0 (sklEdpTransPipe 0x82004002)
check 1 (sklEdpTransPipe 0x82005006)
check 2 (sklEdpTransPipe 0x82006002)
check -1 (sklEdpTransPipe 0x02005002)
check 0x6F400 (sklTransReg true 1 0x60400)
check 0x7F008 (sklTransConfReg true 1)
check 1 (sklSkuOf 0x3EA0)
check 1 (sklSkuOf 0x3EA9)
check 1 (sklSkuOf 0x9B41)
check 2 (sklSkuOf 0x87CA)
check 0 (sklSkuOf 0x9BC5)
// Wave 7: DDI_A_4_LANES preservation on Gen9 eDP port A (0x64000) across enable/retrain.
check 0x80000016 (ddiBufCtrlVal 9 0 true 4 0x00000010 0 0)
check 0x81000016 (ddiBufCtrlVal 9 0 true 4 0x80000016 (1 <<< 24) 0)
check 0x80000002 (ddiBufCtrlVal 9 0 true 2 0x00000002 0 0)
check 0x80000006 (ddiBufCtrlVal 9 0 true 4 -1 0 0)
check 0x80000006 (ddiBufCtrlVal 9 1 true 4 0x00000010 0 0)
check 24 (rawclkFreqVal 9 false false)
check 300000 (hdmiMaxTmds 9 600000 2)
check 0 (hdmiScrambleBits 9 true true)
// Wave 11: VBT Block 43 bounds, BDB >= 191 controller index, SPT/KBP/CNP+ vs BXT/GLK/Gen11+
// controller normalization, active-low polarity preservation, and SPT/CNP PWM frequency bounds.
check true (vbtValidPanelType 0)
check true (vbtValidPanelType 15)
check false (vbtValidPanelType 16)
check false (vbtValidPanelType 255)
check 1 (vbtBlcEntryOffset 97 6 0)
check 91 (vbtBlcEntryOffset 97 6 15)
check -1 (vbtBlcEntryOffset 96 6 15)
check -1 (vbtBlcEntryOffset 97 2 0)
check -1 (vbtBlcControlOffset 190 129 6 0)
check 113 (vbtBlcControlOffset 191 129 6 0)
check 128 (vbtBlcControlOffset 191 129 6 15)
check -1 (vbtBlcControlOffset 191 128 6 15)
check (struct (2, 1, 200)) (vbtDecodeBlcEntry 0x06 200)
check (struct (2, 1)) (vbtDecodeBlcControl 0x12)
check 0 (normalizeBacklightController 0x5916 9 false 1)  // SPT/KBP: single controller 0
check 0 (normalizeBacklightController 0x3E9B 9 true 1)   // CNP/CMP: single controller 0
check 1 (normalizeBacklightController 0x3184 9 false 1)  // GLK/BXT: 2 controllers (0/1)
check 0 (normalizeBacklightController 0x3184 9 false 2)  // GLK/BXT: out-of-range -> 0
check 1 (normalizeBacklightController 0x9A49 12 false 1) // TGL/ICP+: 2 controllers (0/1)
check true (resolveBacklightActiveLow 2 1 0)
check false (resolveBacklightActiveLow 2 0 (1 <<< 29))
check true (resolveBacklightActiveLow -1 0 (1 <<< 29))
check false (resolveBacklightActiveLow -1 0 0)
check ((1 <<< 31) ||| (1 <<< 29)) (backlightCtlVal true true)
check (1 <<< 29) (backlightCtlVal true false)
check 0xFFFF (sptBacklightPwmPeriod 24000000 1 1)
check 30 (sptBacklightPwmPeriod 24000000 50000 16)
// Wave 12: VBT Block 43 method->type (BDB >= 191) DDI PWM vs non-PWM / eDP AUX detection.
check true (vbtBlcUsesPchPwm -1 -1)
check true (vbtBlcUsesPchPwm 2 -1)
check true (vbtBlcUsesPchPwm 2 vbtBlcMethodDisplayDdi)
check false (vbtBlcUsesPchPwm 2 vbtBlcMethodPmic)
check false (vbtBlcUsesPchPwm 2 vbtBlcMethodLpss)
check false (vbtBlcUsesPchPwm 2 vbtBlcMethodDsiDcs)
check false (vbtBlcUsesPchPwm 2 vbtBlcMethodPanelDriver)
check false (vbtBlcUsesPchPwm 2 vbtBlcMethodVesaEdpAux)
check false (vbtBlcUsesPchPwm 0 vbtBlcMethodDisplayDdi)
check true (vbtBlcIsAux 2 vbtBlcMethodVesaEdpAux)
check false (vbtBlcIsAux 2 vbtBlcMethodDisplayDdi)
check false (vbtBlcIsAux 2 vbtBlcMethodDsiDcs)
check (struct (5, 0)) (vbtDecodeBlcControl 0x05)
check (struct (3, 0)) (vbtDecodeBlcControl 0x03)
// Wave 13: eDP AUX/DPCD backlight capability/mode/control/8-vs-16-bit scaling.
check 0x701 edpDpcdGeneralCap1
check 0x702 edpDpcdBacklightAdjCap
check 0x703 edpDpcdGeneralCap2
check 0x704 edpDpcdGeneralCap3
check 0x720 edpDpcdDisplayControl
check 0x721 edpDpcdBacklightModeSet
check 0x722 edpDpcdBacklightBrightnessMsb
check 0x723 edpDpcdBacklightBrightnessLsb
check (struct (true, true, true, 0xFFFF)) (edpAuxBlcDecodeCaps 0x05 0x06 0x00 0x00)
check (struct (true, false, false, 0xFF)) (edpAuxBlcDecodeCaps 0x01 0x02 0x00 0x00)
check (struct (false, true, false, 0)) (edpAuxBlcDecodeCaps 0x05 0x01 0x00 0x00)
check (struct (false, false, false, 0)) (edpAuxBlcDecodeCaps -1 0x06 0x00 0x00)
check 0x0A (edpAuxBlcModeVal 0x08 true)
check 0x08 (edpAuxBlcModeVal 0x0A false)
check -1 (edpAuxBlcModeVal -1 true)
check 0x11 (edpAuxBlcDisplayCtlVal 0x10 true)
check 0x10 (edpAuxBlcDisplayCtlVal 0x11 false)
check -1 (edpAuxBlcDisplayCtlVal -1 false)
for pct = 0 to 100 do
    check pct (edpAuxBlcPctFromLevel (edpAuxBlcLevelFromPct pct false) false)
    check pct (edpAuxBlcPctFromLevel (edpAuxBlcLevelFromPct pct true) true)
// Wave 14: eDP AUX PWM frequency programming (0x724..0x726, 0x728, 0x72A..0x72F),
// dynamic/vblank-synced update flags (0x702[7:6]), and hybrid PWM-pin + AUX-enable detection.
check 0x724 edpDpcdPwmgenBitCount
check 0x725 edpDpcdPwmgenBitCountCapMin
check 0x726 edpDpcdPwmgenBitCountCapMax
check 0x728 edpDpcdBacklightFreqSet
check 0x72A edpDpcdBacklightFreqCapMinMsb
check 0x72C edpDpcdBacklightFreqCapMinLsb
check 0x72D edpDpcdBacklightFreqCapMaxMsb
check 0x72F edpDpcdBacklightFreqCapMaxLsb
check (1 <<< 6) edpBlcDynamicCap
check (1 <<< 7) edpBlcVblankUpdateCap
check (1 <<< 7) edpBlcVblankUpdateEn
check (struct (true, true, true, false, false, true)) (edpAuxBlcDecodeFlags 0x05 0xE6)
check (struct (false, false, false, true, true, true)) (edpAuxBlcDecodeFlags 0x05 0x01)
check true (edpAuxBlcIsHybrid 0x05 0x01)
check false (edpAuxBlcIsHybrid 0x01 0x01)
check false (edpAuxBlcIsHybrid -1 0x01)
check (struct (false, false, false, false, false, false)) (edpAuxBlcDecodeFlags 0x05 -1)
check 0x1A (edpAuxBlcFreqEnVal 0x12 true)
check 0x12 (edpAuxBlcFreqEnVal 0x1A false)
check -1 (edpAuxBlcFreqEnVal -1 true)
check 0x5A (edpAuxBlcModeValEx 0x40 true true true)
check 0x91 (edpAuxBlcDisplayCtlValEx 0x10 true true)
check -1 (edpAuxBlcDisplayCtlValEx -1 true true)
check 0x010203 (edpAuxBlcDecodeFreqCap 0x01 0x02 0x03)
check -1 (edpAuxBlcDecodeFreqCap 0x01 -1 0x03)
check (struct (true, 8, 16)) (edpAuxBlcDecodePwmgenRange 0xE8 0xF0)
check (struct (false, 0, 0)) (edpAuxBlcDecodePwmgenRange 0x0C 0x08)
check (struct (true, 16, 2)) (edpAuxBlcCalcFreqPreDivider 200 8 16 0 0)
check 206 (edpAuxBlcFreqHzFromPreDivider 2 16)
check (struct (false, 0, 0)) (edpAuxBlcCalcFreqPreDivider 50000000 8 16 0 0)
check -1 (edpAuxBlcEncodeFreqSet 0)
check 255 (edpAuxBlcEncodeFreqSet 255)
check -1 (edpAuxBlcDecodeFreqSet -1)
// Wave 15: dynamic backlight cap gating and PWMGEN_BIT_COUNT readback verification.
check 0x1A (edpAuxBlcDynamicVal 0x0A true true)
check 0x0A (edpAuxBlcDynamicVal 0x1A true false)
check -1 (edpAuxBlcDynamicVal 0x0A false true)
check 0x0A (edpAuxBlcDynamicVal 0x1A false false)
check -1 (edpAuxBlcDynamicVal -1 true true)
check true (edpAuxBlcPwmgenMatches 0x10 16)
check true (edpAuxBlcPwmgenMatches 0xF0 16)
check false (edpAuxBlcPwmgenMatches 0x0F 16)
check false (edpAuxBlcPwmgenMatches -1 16)
check false (edpAuxBlcPwmgenMatches 0x10 17)
// Wave 16: BIOS 0x721[3] / 0x728 preservation check & AUD_TS_CDCLK_N ratio guard.
check true (edpAuxBlcHasValidBiosFreq 0x0A 0x05)
check true (edpAuxBlcHasValidBiosFreq 0x08 0x01)
check true (edpAuxBlcHasValidBiosFreq 0x08 0xFF)
check false (edpAuxBlcHasValidBiosFreq 0x08 0x00)
check false (edpAuxBlcHasValidBiosFreq 0x02 0x05)
check false (edpAuxBlcHasValidBiosFreq -1 0x05)
check false (edpAuxBlcHasValidBiosFreq 0x0A -1)
check -1 (audioTsCdclkN 0)
check -1 (audioTsCdclkN -1)
check -1 (audioTsCdclkN 399)
check 1 (audioTsCdclkN 400)
check 432 (audioTsCdclkN 172800)
check 1632 (audioTsCdclkN 652800)
// Wave 17: edpAuxBlcBiosFreqAction (0=clear, 1=keep unreadable, 2=keep+record).
check 2 (edpAuxBlcBiosFreqAction 0x0A 0x05)
check 2 (edpAuxBlcBiosFreqAction 0x08 0x01)
check 2 (edpAuxBlcBiosFreqAction 0x08 0xFF)
check 1 (edpAuxBlcBiosFreqAction 0x0A -1)
check 0 (edpAuxBlcBiosFreqAction 0x08 0x00)
check 0 (edpAuxBlcBiosFreqAction 0x02 0x05)
check 0 (edpAuxBlcBiosFreqAction -1 0x05)
// Wave 18: displayVer >= 13 (pwXelpd = 2) audioWellIsOn guard for adOnCdclkChange.
check false (audioWellIsOn 0x00000001 2)
check false (audioWellIsOn 0x00000009 2)
check false (audioWellIsOn -1 2)
check true (audioWellIsOn 0x00000005 2)
check true (audioWellIsOn 0x0000000D 2)
// Wave 19: deferred adPowerGet TS_CDCLK sync & mdEdpAuxBlcResolveFreq parity checks.
check 1 (audioPowerWellIdx 2)
check 2 (audioPowerWellIdx 1)
check 432 (audioTsCdclkN 172800)
check 768 (audioTsCdclkN 307200)
check 1632 (audioTsCdclkN 652800)
check 2 (edpAuxBlcBiosFreqAction 0x0A 0x05)
check 0 (edpAuxBlcBiosFreqAction 0x08 0x00)
check 0 (edpAuxBlcBiosFreqAction -1 0x05)
// Wave 20: shared IntelScanout.audioShouldSyncTsCdclk pure predicate.
check false (audioShouldSyncTsCdclk false 13 false -1 307200)
check false (audioShouldSyncTsCdclk false 13 true -1 652800)
check false (audioShouldSyncTsCdclk true 12 false -1 307200)
check false (audioShouldSyncTsCdclk true 9 false 307200 652800)
check false (audioShouldSyncTsCdclk true 13 true 307200 307200)
check true (audioShouldSyncTsCdclk true 13 false 307200 307200)
check true (audioShouldSyncTsCdclk true 13 false -1 652800)
check true (audioShouldSyncTsCdclk true 13 true -1 172800)
check true (audioShouldSyncTsCdclk true 13 true 307200 652800)
check true (audioShouldSyncTsCdclk true 14 true 307200 400)
check false (audioShouldSyncTsCdclk true 13 false -1 399)
check false (audioShouldSyncTsCdclk true 13 false 307200 0)
check false (audioShouldSyncTsCdclk true 13 true 307200 -1)

// Double-buffered handoff on CFL-S 3E98: 1920x1080, 7680 bytes of pixels in
// a 7936 byte pitch, at a nonzero GGTT offset. Synthetic register values.
let fbSurface = 0x01234000
let fbPitch = 7936
let fbAperture = 0x10000000L
let plane pipe surface =
    let d = pipe * 0x1000
    [0x70180 + d, 0x84000000; 0x70188 + d, fbPitch / 64; 0x70190 + d, (1079 <<< 16) ||| 1919
     0x7019C + d, surface; 0x701AC + d, surface]
let edpRoute source = [0x7F008, 0xC0000000; 0x6F400, 0x82000006 ||| (source <<< 12)]
let regularRoute pipe = [0x70008 + pipe * 0x1000, 0xC0000000]
let wellsOn = [0x45404, 0x50000000]
// Later entries win, like a register override.
let handoffAt surface aperture regs =
    let values = Map.ofList regs
    let read r = Map.tryFind r values |> Option.defaultValue 0
    gen9AdoptPipe 0x3E98 (gen9PoweredPipes read) surface 1920 1080 fbPitch aperture read
let handoff regs = handoffAt fbSurface fbAperture regs

for pipe, source in [0,0; 0,4; 1,5; 2,6] do
    check pipe (handoff (wellsOn @ plane pipe fbSurface @ edpRoute source))
for pipe in 0..2 do
    check pipe (handoff (wellsOn @ plane pipe fbSurface @ regularRoute pipe))
    check -1 (handoff (wellsOn @ plane pipe fbSurface))

let edpB = wellsOn @ plane 1 fbSurface @ edpRoute 5
for reg, value in
    [0x7F008, 0; 0x7F008, 0x80000000; 0x7F008, 0x40000000; 0x7F008, -1
     0x6F400, 0; 0x6F400, -1; 0x6F400, 0x02005006; 0x6F400, 0x83005006; 0x6F400, 0x92005006
     0x6F400, 0x82000006; 0x6F400, 0x82003006; 0x6F400, 0x82006006
     0x71180, 0x04000000; 0x71180, 0x84000400; 0x71180, -1; 0x71188, 120; 0x71190, (1199 <<< 16) ||| 1919
     0x7119C, 0x02000000; 0x711AC, 0x02000000; 0x711AC, -1; 0x711A4, 4] do
    check -1 (handoff (edpB @ [reg, value]))
for conf in [0; 0x80000000; 0x40000000; -1] do
    check -1 (handoff (wellsOn @ plane 1 fbSurface @ [0x71008, conf]))

// A stale plane on stopped pipe A must not hide B. A running or unreadable
// pipe A showing any part of the surface is a clone; another surface is not.
let staleA = edpB @ plane 0 fbSurface
check 1 (handoff staleA)
check -1 (handoff (staleA @ [0x70008, -1]))
check -1 (handoff (staleA @ [0x70008, 0x80000000]))
check -1 (handoff (staleA @ regularRoute 0))
check -1 (handoff (staleA @ regularRoute 0 @ [0x70180, 0x84000400]))
check -1 (handoff (edpB @ plane 0 (fbSurface + 0x1000) @ regularRoute 0))
check 1 (handoff (edpB @ plane 0 0x03000000 @ regularRoute 0))
check -1 (handoff (wellsOn @ plane 0 fbSurface @ regularRoute 0 @ plane 2 fbSurface @ regularRoute 2))

// Overlap from either side. The surface ends at 01A60800, and a same-sized
// plane at 00A07000 ends 2 KiB below it.
for start, expected in
    [0x01A60000, -1; 0x01A61000, 1; 0x01233000, -1; 0x00A08000, -1; 0x00A07000, 1] do
    check expected (handoff (edpB @ plane 0 start @ regularRoute 0))
    check 1 (handoff (edpB @ plane 0 start)) // stopped
// A tiled or half-latched plane below the surface has no known end.
for reg, value in [0x70180, 0x84000400; 0x701AC, 0x00A06000] do
    check -1 (handoff (edpB @ plane 0 0x00A07000 @ regularRoute 0 @ [reg, value]))

// Color key and async flip stay on the CPU aperture, which readPlane still
// accepts. They don't matter on an unrelated plane.
for flags in [1 <<< 21; 1 <<< 22; 3 <<< 21; 1 <<< 9] do
    let flagged = edpB @ [0x71180, 0x84000000 ||| flags]
    let values = Map.ofList flagged
    check (Some (struct (fbSurface, 1920, 1080, fbPitch)))
          (readPlane 0x3E98 9 1 fbAperture (fun r -> Map.tryFind r values |> Option.defaultValue 0))
    check -1 (handoff flagged)
    check 1 (handoff (edpB @ plane 0 0x03000000 @ regularRoute 0 @ [0x70180, 0x84000000 ||| flags]))

// Forbidden registers fault. With PW2 off only pipe A and the eDP transcoder
// may be read, and with its state unreadable no plane or transcoder at all.
let handoffWithout forbidden regs =
    let values = Map.ofList regs
    let read r =
        if forbidden r then failwithf "unsafe read %x" r
        Map.tryFind r values |> Option.defaultValue 0
    gen9AdoptPipe 0x3E98 (gen9PoweredPipes read) fbSurface 1920 1080 fbPitch fbAperture read
// Regular transcoders A/B/C (timing, DDI, clock select, conf), planes B/C.
let inPw2 r =
    (r >= 0x60000 && r < 0x63000) || (r >= 0x46140 && r < 0x4614C) ||
    r = 0x70008 || (r >= 0x71000 && r < 0x73000)
for wells, pipes in
    [-1, 0; 0, 1; 0x10000000, 1; 0x20000000, 1; 0x80000000, 1; 0xB0000000, 1; 0x40000000, 3; 0x50000000, 3] do
    check pipes (gen9PoweredPipes (fun r -> check 0x45404 r; wells))
check -1 (handoffWithout (fun r -> r >= 0x60000 && r < 0x80000) ([0x45404, -1] @ plane 0 fbSurface @ regularRoute 0))
check 0 (handoff (wellsOn @ plane 0 fbSurface @ regularRoute 0))
// PW2 off, or requested but not up: only a provably running eDP on pipe A is
// adopted. Regular transcoder A looks enabled here, but must not be read.
for wells in [0; 0x10000000; 0x80000000; 0xB0000000] do
    let regularA = [0x45404, wells] @ plane 0 fbSurface @ regularRoute 0
    check -1 (handoffWithout inPw2 regularA)
    for source in [0; 4] do
        let edpA = regularA @ edpRoute source
        check 0 (handoffWithout inPw2 edpA)
        for reg, value in
            [0x7F008, -1; 0x7F008, 0; 0x7F008, 0x80000000; 0x7F008, 0x40000000
             0x6F400, -1; 0x6F400, 0; 0x6F400, 0x02000006; 0x6F400, 0x83000006; 0x6F400, 0x92000006
             0x6F400, 0x82003006; 0x6F400, 0x82005006; 0x6F400, 0x82006006] do
            check -1 (handoffWithout inPw2 (edpA @ [reg, value]))
// With PW2 up, eDP on pipe A still leaves regular transcoder A alone.
for source in [0; 4] do
    check 0 (handoffWithout ((=) 0x70008) (wellsOn @ plane 0 fbSurface @ edpRoute source))

// Exact aperture end, then the last surface whose padded end still aligns
// up to 1 MiB within a signed 32-bit GGTT offset.
let fbEnd = int64 fbSurface + int64 fbPitch * 1080L
check 1 (handoffAt fbSurface fbEnd edpB)
check -1 (handoffAt fbSurface (fbEnd - 1L) edpB)
for surface, expected in [0x7F6C4000, 1; 0x7F6C5000, -1; 0x80000000, -1] do
    check expected (handoffAt surface 0x100000000L (wellsOn @ plane 1 surface @ edpRoute 5))
printfn "PASS: Gen9 SST handoff, PWM, PPS blank/restore (20x scalar), EDID 6/8 bpc+dither, cold-core CDCLK WA#1183, 8.64->8.1 GHz VCO detection, TRANSCODER_EDP, DDI_A_4_LANES preservation, Gen9 rawclk/HDMI guards, CFL/WHL/CML SKUs, KBL-U/SKL-U eDP/DP tables, VBT Block 43 bounds/BDB191/controller/active-low polarity/method->type eDP AUX gating, Wave 13 eDP AUX/DPCD backlight 8/16-bit scaling, Wave 14 eDP AUX PWM freq/dynamic/vblank/hybrid flags, Wave 15 dynamic cap gating & PWMGEN readback, Wave 16 BIOS 0x721[3]/0x728 preservation & AUD_TS_CDCLK_N guard, Wave 17 edpAuxBlcBiosFreqAction helper, Wave 18 displayVer>=13 audioWellIsOn guard for adOnCdclkChange, Wave 19 deferred adPowerGet TS_CDCLK sync & mdEdpAuxBlcResolveFreq parity, Wave 20 audioShouldSyncTsCdclk predicate, CFL-S double-buffered handoff pipe selection, lost route and failed posting reads"

// test_intel_gen9_panel_linux.sh emits the reference trace from i915 C.
if fsi.CommandLineArgs.Length > 1 then
    let lines = System.IO.File.ReadAllLines(fsi.CommandLineArgs.[1])
    if lines.Length = 0 then failwith "no i915 traces"
    for line in lines do
        let a = line.Split(' ', 6)
        let input i = System.Convert.ToInt32(a.[i], 16)
        check a.[5] (cycle (input 0) (input 1) (input 2) (input 3) (input 4))
    printfn "PASS: %d i915 PPS/PWM differential traces" lines.Length
