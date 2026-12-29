// tools/build/b path rbtc -> rbtc --run --entry main drivers/graphics/intel/intel_scanout.fs scripts/IntelPipeChecks.fs
module IntelPipeChecks
open IntelScanout

// Synthetic register bank, not evidence from a panel. Model both asynchronous
// edges (transcoder state and the SURFLIVE latch) and refusal at each stage.
let mode =
    { Clock = 148500; Width = 1920; HStart = 2008; HEnd = 2052; HTotal = 2200
      Height = 1080; VStart = 1084; VEnd = 1089; VTotal = 1125; Flags = 3 }

let checkPipe (bank: int[]) port fault =
    let t = if port = 0 then 0x6F000 else 0x60000
    let conf = t + 0x10008
    let get reg = bank.[reg / 4]
    let put reg value = bank.[reg / 4] <- value
    let mutable invalid = false
    let mutable writes = 0
    let mutable waits = 0
    let surface = 0x200000
    let read reg = get reg
    let write reg value =
        writes <- writes + 1
        if reg = 0x70180 && value < 0 && get conf <> 0xC0000000 then invalid <- true
        if reg = conf && value < 0 && get (t + 0x400) >= 0 then invalid <- true
        if reg <> conf && reg <> 0x46140 && reg <> 0x45270 && reg <> 0x6001C && reg <> 0x70030 &&
           (reg < 0x70180 || reg > 0x701A4) && (reg < t || reg > t + 0x44) &&
           reg <> t + 0x400 && reg <> t + 0x410 then invalid <- true
        if fault <> 1 || reg <> t + 8 then put reg value
    let delay us =
        waits <- waits + 1
        if us <> 50 then invalid <- true
        if get conf < 0 && fault <> 2 then
            put conf 0xC0000000
            if fault <> 3 then put 0x70040 (get 0x70040 + 1)
            if fault <> 4 then put 0x701AC (get 0x7019C)
    let buf = 0x64000 + port * 256
    let pll = if port = 0 then 0 else 1
    put 0x45404 (0x50000001 ||| (4 <<< (port * 2)))
    put 0x45008 0xC0000000
    put 0x46010 0xC0000000
    put 0x6C058 (3 ||| (3 <<< (pll * 6)))
    put 0x6C05C ((1 + 2 * pll) <<< (port * 3))
    put 0x6C060 (1 ||| (1 <<< (pll * 8)))
    put 0x7027C (879 <<< 16)
    put 0x70240 0x80000010
    put 0xC7200 0x80000008
    put 0xC7204 7
    put 0xC4000 (if port = 0 then 0 else 1 <<< (port + 20))
    put buf 0x80000002
    put (buf + 64) 0x80040300
    put (t + 8) 0x2345678
    put 0x7019C 4096
    put 0x70188 40
    put 0x6001C 0x031F0257
    match sklIdleLink read with
    | None -> false
    | Some link ->
        if fault = 5 then put 0x6C060 0
        if fault = 6 then put 0x71008 0xC0000000
        if fault = 7 then put 0x45404 0
        if fault = 8 then put 0x70240 0
        if fault = 9 then put (buf + 64) 0x80040200
        if fault = 10 then put (if port = 0 then 0xC7204 else 0xC4000) 0
        if fault = 11 then put 0x6C05C (get 0x6C05C ||| (1 <<< (15 + port)))
        if fault = 12 then put 0x72180 0x84000000
        if fault = 13 then put 0x6C058 (get 0x6C058 ||| (32 <<< (6 * pll)))
        if fault = 16 then put 0x6F800 0x80000000
        if fault = 17 then put 0x6F900 0x80000000
        if fault = 18 then put 0x6C058 (get 0x6C058 ||| 16)
        if fault = 19 then put 0x70240 0x80000001
        if fault = 20 then put 0x7027C -1
        if fault = 21 then put 0x7027C 0x0000000F
        if fault = 22 then put 0x7027C (892 <<< 16)
        let bytes = int64 surface + 7680L * 1080L - (if fault = 14 then 1L else 0L)
        let m = if fault = 15 then { mode with HStart = 1920 } else mode
        let ok = startSklPipe link m surface 7680 bytes read write delay
        if invalid || link.Port <> port || link.Rate <> 270000 || link.Lanes <> 2 || not link.Enhanced then false
        elif fault <> 0 then
            not ok && (if fault >= 5 then writes = 0 else writes > 0 && waits <= 4002) &&
            get conf = 0 && get (t + 0x400) = 0 && get 0x70180 = 0 && get 0x7019C = 4096 &&
            get (t + 8) = 0x2345678 && get 0x6001C = 0x031F0257 && get 0x70188 = 40 && get 0x46140 = 0
        else
            let route =
                if port = 0 then get 0x6F400 = 0x82030002 && get 0x46140 = 0
                else
                    match externalRoute 0 read with
                    | Some (struct (p, 2)) -> p = port && externalHpd read = (1 <<< (port - 1))
                    | _ -> false
            match readPlane 0x1916 9 0 bytes read with
            | Some (struct (s, w, h, pitch)) ->
                ok && route && s = surface && w = 1920 && h = 1080 && pitch = 7680 &&
                get t = 0x0897077F && get (t + 12) = 0x04640437 && get 0x45270 = 119 && waits = 2
            | None -> false

let checkPipeBpc (bank: int[]) port bpc dither clock w h ht vt lanes =
    let t = if port = 0 then 0x6F000 else 0x60000
    let conf = t + 0x10008
    let get reg = bank.[reg / 4]
    let put reg value = bank.[reg / 4] <- value
    let mutable writes = 0
    let surface = 0x200000
    let pitch = ((w * 4 + 63) / 64) * 64
    let read reg = get reg
    let write reg value =
        writes <- writes + 1
        put reg value
    let delay _ =
        if get conf < 0 then
            put conf 0xC0000000
            put 0x70040 (get 0x70040 + 1)
            put 0x701AC (get 0x7019C)
    let buf = 0x64000 + port * 256
    let pll = if port = 0 then 0 else 1
    let widthField = (lanes - 1) <<< 1
    put 0x45404 (0x50000001 ||| (4 <<< (port * 2)))
    put 0x45008 0xC0000000
    put 0x46010 0xC0000000
    put 0x6C058 (3 ||| (3 <<< (pll * 6)))
    put 0x6C05C ((1 + 2 * pll) <<< (port * 3))
    put 0x6C060 (1 ||| (1 <<< (pll * 8)))
    put 0x7027C (879 <<< 16)
    put 0x70240 0x80000010
    put 0xC7200 0x80000008
    put 0xC7204 7
    put 0xC4000 (if port = 0 then 0 else 1 <<< (port + 20))
    put buf (0x80000000 ||| widthField)
    put (buf + 64) 0x80040300
    let m =
        { Clock = clock; Width = w; HStart = w + 32; HEnd = w + 64; HTotal = ht
          Height = h; VStart = h + 4; VEnd = h + 9; VTotal = vt; Flags = 3 }
    let link = { Port = port; Rate = 270000; Lanes = lanes; Enhanced = true }
    let bytes = int64 surface + int64 pitch * int64 h
    let ok = startSklPipeBpc link m bpc dither surface pitch bytes read write delay
    struct (ok, writes, get 0x70030, get (t + 0x410), get (t + 0x30), get (t + 0x40))

let checkSklDpll () =
    let struct (ok1, c1, c2) = sklCalcWrpll 148500
    let struct (ok2, o1, o2) = sklCalcWrpll 594000
    let struct (ok3, _, _) = sklCalcWrpll 0
    let struct (ok4, _, _) = sklCalcWrpll 600000
    let struct (ok5, _, _) = sklCalcWrpll 25175
    let struct (ok6, _, _) = sklCalcWrpll 74250
    let struct (ok7, _, _) = sklCalcWrpll 241500
    let struct (ok8, _, _) = sklCalcWrpll 297000
    let near target actual = actual >= target - 2 && actual <= target + 2
    let struct (_, f5, g5) = sklCalcWrpll 25175
    let struct (_, f6, g6) = sklCalcWrpll 74250
    let struct (_, f7, g7) = sklCalcWrpll 241500
    let struct (_, f8, g8) = sklCalcWrpll 297000
    sklDpllCtlReg 0 = 0x46010 && sklDpllCtlReg 1 = 0x46014 &&
    sklDpllCtlReg 2 = 0x46040 && sklDpllCtlReg 3 = 0x46044 && sklDpllCtlReg 4 = -1 &&
    sklDpllCfgcr1Reg 0 = -1 && sklDpllCfgcr1Reg 1 = 0x6C040 && sklDpllCfgcr1Reg 3 = 0x6C050 &&
    sklDpllCfgcr2Reg 1 = 0x6C044 && sklDpllCfgcr2Reg 3 = 0x6C054 && sklDpllCfgcr2Reg 4 = -1 &&
    sklDpLinkRateCode 540000 = 0 && sklDpLinkRateCode 270000 = 1 && sklDpLinkRateCode 162000 = 2 &&
    sklDpLinkRateCode 324000 = 3 && sklDpLinkRateCode 216000 = 4 && sklDpLinkRateCode 432000 = 5 &&
    sklDpLinkRateCode 810000 = -1 &&
    sklDpllCtrl1Dp 0 270000 false = 3 && sklDpllCtrl1Dp 1 540000 true = (17 <<< 6) &&
    sklDpllCtrl1Dp 4 270000 false = -1 &&
    sklDpllCtrl1Hdmi 0 = -1 && sklDpllCtrl1Hdmi 1 = (33 <<< 6) && sklDpllCtrl1Hdmi 3 = (33 <<< 18) &&
    sklDpllCtrl2Port 0 0 = 1 && sklDpllCtrl2Port 1 2 = (5 <<< 3) && sklDpllCtrl2Port 5 0 = -1 &&
    sklDpllCtrl2Mask 1 = ((7 <<< 3) ||| (1 <<< 16)) &&
    ok1 && c1 < 0 && near 148500 (sklWrpllGetFreq c1 c2) &&
    ok2 && o1 < 0 && near 594000 (sklWrpllGetFreq o1 o2) &&
    not ok3 && not ok4 &&
    ok5 && near 25175 (sklWrpllGetFreq f5 g5) &&
    ok6 && near 74250 (sklWrpllGetFreq f6 g6) &&
    ok7 && near 241500 (sklWrpllGetFreq f7 g7) &&
    ok8 && near 297000 (sklWrpllGetFreq f8 g8) &&
    sklWrpllGetFreq 0 c2 = 0

let checkSklDdbWm () =
    let struct (s0, e0) = sklDdbAlloc 0 1 1920 0 0
    let struct (d0s, d0e) = sklDdbAlloc 0 3 1920 1920 0
    let struct (d1s, d1e) = sklDdbAlloc 1 3 1920 1920 0
    let struct (a0s, a0e) = sklDdbAlloc 0 3 1920 1280 0
    let struct (a1s, a1e) = sklDdbAlloc 1 3 1920 1280 0
    let struct (t0s, t0e) = sklDdbAlloc 0 7 1920 1920 1280
    let struct (t1s, t1e) = sklDdbAlloc 1 7 1920 1920 1280
    let struct (t2s, t2e) = sklDdbAlloc 2 7 1920 1920 1280
    let struct (badS, badE) = sklDdbAlloc 1 1 1920 0 0
    let struct (zS, zE) = sklDdbAlloc 0 3 1920 0 0
    let w0 = sklWmBlocks 1920 148500 0
    let w20 = sklWmBlocks 1920 148500 20
    s0 = 0 && e0 = 892 &&
    d0s = 0 && d0e = 446 && d1s = 446 && d1e = 892 &&
    a0s = 0 && a0e = a1s && a1e = 892 &&
    t0s = 0 && t0e = t1s && t1e = t2s && t2e = 892 &&
    badS = 0 && badE = 0 && zS = 0 && zE = 0 &&
    sklBufCfg 0 884 = (883 <<< 16) && sklBufCfg 884 892 = (884 ||| (891 <<< 16)) &&
    sklBufCfg -1 10 = -1 && sklBufCfg 10 10 = -1 && sklBufCfg 0 893 = -1 &&
    w0 = 16 && w20 = 25 &&
    sklWmEncode true 1 w0 884 = ((1 <<< 31) ||| (1 <<< 14) ||| 16) &&
    sklWmEncode true 1 884 884 = 0 && sklWmEncode true 1 0 884 = 0 &&
    sklWmEncode true 32 16 884 = 0

let checkSklDdbPartition () =
    let checkMask mask w0 w1 w2 =
        let mutable ok = true
        let mutable sumBlocks = 0
        let starts = Array.zeroCreate<int> 3
        let ends = Array.zeroCreate<int> 3
        let mutable cnt = 0
        for p = 0 to 2 do
            let struct (ps, pe, cs, ce) = sklDdbPartition p mask w0 w1 w2
            if (mask &&& (1 <<< p)) = 0 then
                if ps <> 0 || pe <> 0 || cs <> 0 || ce <> 0 then ok <- false
            else
                if ps < 0 || ps >= pe || pe <> cs || cs >= ce || ce > sklDdbSize then ok <- false
                elif ps % sklDdbAlign <> 0 || pe % sklDdbAlign <> 0 || cs % sklDdbAlign <> 0 || ce % sklDdbAlign <> 0 then ok <- false
                elif ce - cs <> sklCursorBlocks || pe - ps < sklDdbAlign then ok <- false
                elif sklBufCfg ps pe < 0 || sklBufCfg cs ce < 0 then ok <- false
                else
                    starts.[cnt] <- ps
                    ends.[cnt] <- ce
                    cnt <- cnt + 1
                    sumBlocks <- sumBlocks + (ce - ps)
        for i = 0 to cnt - 1 do
            for j = i + 1 to cnt - 1 do
                if starts.[i] < ends.[j] && starts.[j] < ends.[i] then ok <- false
        ok && cnt > 0 && sumBlocks = sklDdbSize
    let struct (p1s, p1e, c1s, c1e) = sklDdbPartition 0 1 1920 0 0
    let struct (d0s, d0e, _, d0ce) = sklDdbPartition 0 3 1920 1920 0
    let struct (d1s, d1e, _, d1ce) = sklDdbPartition 1 3 1920 1920 0
    let struct (t0s, _, _, t0ce) = sklDdbPartition 0 7 1920 1920 1920
    let struct (t1s, _, _, t1ce) = sklDdbPartition 1 7 1920 1920 1920
    let struct (t2s, _, _, t2ce) = sklDdbPartition 2 7 1920 1920 1920
    let struct (bad0, bad1, bad2, bad3) = sklDdbPartition 0 3 1920 0 0
    let struct (badP0, badP1, badP2, badP3) = sklDdbPartition 3 7 1920 1920 1920
    let struct (z0, z1, z2, z3) = sklDdbPartition 0 0 1920 1920 1920
    let struct (pr0, pr1) = sklDdbPipeRange 1 5 1920 0 1920
    let struct (ac0, ac1) = sklDdbPipeRange 2 5 1920 0 1920
    let mutable allOk = true
    for mask = 1 to 7 do
        if not (checkMask mask 1920 1920 1920) then allOk <- false
        if not (checkMask mask 1920 1280 2560) then allOk <- false
        if not (checkMask mask 3840 120 120) then allOk <- false
        if not (checkMask mask 120 3840 120) then allOk <- false
        if not (checkMask mask 1920 1920 1280) then allOk <- false
    allOk &&
    p1s = 0 && p1e = 884 && c1s = 884 && c1e = 892 &&
    d0s = 0 && d0e = 436 && d0ce = 444 && d1s = 444 && d1e = 884 && d1ce = 892 &&
    t0s = 0 && t0ce = 296 && t1s = 296 && t1ce = 592 && t2s = 592 && t2ce = 892 &&
    bad0 = 0 && bad1 = 0 && bad2 = 0 && bad3 = 0 &&
    badP0 = 0 && badP1 = 0 && badP2 = 0 && badP3 = 0 &&
    z0 = 0 && z1 = 0 && z2 = 0 && z3 = 0 &&
    pr0 = 0 && pr1 = 0 && ac0 = 444 && ac1 = 892

let checkSklCdclk () =
    let mutable calls = 0
    let mutable delays = 0
    let mutable lastCmd = -1
    let mutable lastData = -1
    let mutable failOn = 0
    let mutable readyAfter = 0
    let mutable commitFail = false
    let pcode cmd data =
        calls <- calls + 1
        lastCmd <- cmd
        lastData <- data
        if cmd <> sklPcodeCdclkControl then -1
        elif data = sklCdclkPrepareForChange then
            if calls <= failOn then -1
            elif calls >= readyAfter then sklCdclkReadyForChange
            else 0
        elif commitFail then -1
        else data
    let delay us =
        if us = 100 then delays <- delays + 1 else delays <- -999
    let struct (ok1, v1) = sklCdclkControl 337500 pcode delay
    let c1 = calls
    let d1 = delays
    calls <- 0; delays <- 0; readyAfter <- 5
    let struct (ok2, v2) = sklCdclkControl 675000 pcode delay
    let c2 = calls
    let d2 = delays
    calls <- 0; delays <- 0; readyAfter <- 99
    let struct (ok3, v3) = sklCdclkControl 450000 pcode delay
    let c3 = calls
    let d3 = delays
    let ld3 = lastData
    calls <- 0; delays <- 0; readyAfter <- 0
    let struct (okBad, vBad) = sklCdclkControl 308571 pcode delay
    let cBad = calls
    let dBad = delays
    calls <- 0; delays <- 0; failOn <- 30; readyAfter <- 0
    let struct (okMb, vMb) = sklCdclkControl 450000 pcode delay
    let cMb = calls
    calls <- 0; delays <- 0; failOn <- 0; commitFail <- true
    let struct (okCf, vCf) = sklCdclkControl 540000 pcode delay
    let mutable mapOk = true
    for clk in [| 337500; 450000; 540000; 675000 |] do
        let sel = sklCdclkFreqSel sklCdclkVco8100 clk
        if not (sklValidCdclk clk) || sel < 0 || sklCdclkFromSel sklCdclkVco8100 sel <> clk ||
           sklCdclkCtlVal sklCdclkVco8100 clk < 0 then mapOk <- false
    mapOk &&
    sklCdclkFreqSel sklCdclkVco8100 450000 = 0 &&
    sklCdclkFreqSel sklCdclkVco8100 540000 = 1 &&
    sklCdclkFreqSel sklCdclkVco8100 337500 = 2 &&
    sklCdclkFreqSel sklCdclkVco8100 675000 = 3 &&
    sklCdclkDecimal 337500 = 673 && sklCdclkDecimal 450000 = 898 &&
    sklCdclkDecimal 540000 = 1078 && sklCdclkDecimal 675000 = 1348 &&
    sklCdclkDecimal 617143 = 1232 && sklCdclkDecimal 500 = -1 &&
    sklValidCdclkVco sklCdclkVco8640 308571 && sklValidCdclkVco sklCdclkVco8640 617143 &&
    not (sklValidCdclk 308571) && not (sklValidCdclk 0) && not (sklValidCdclk 652800) &&
    sklCdclkVoltageLevel 337500 = 0 && sklCdclkVoltageLevel 450000 = 1 &&
    sklCdclkVoltageLevel 540000 = 2 && sklCdclkVoltageLevel 675000 = 3 &&
    sklCdclkVoltageLevel 400000 = -1 &&
    ok1 && v1 = 0 && c1 = 2 && d1 = 0 &&
    ok2 && v2 = 3 && c2 = 6 && d2 = 4 &&
    not ok3 && v3 = -1 && c3 = 30 && d3 = 30 && ld3 = sklCdclkPrepareForChange &&
    not okBad && vBad = -1 && cBad = 0 && dBad = 0 &&
    not okMb && vMb = -1 && cMb = 30 &&
    not okCf && vCf = -1 && lastCmd = sklPcodeCdclkControl

let checkSklBufTrans (bank: int[]) =
    let get r = bank.[r / 4]
    let put r v = bank.[r / 4] <- v
    let mutable writes = 0
    let mutable reads = 0
    let read r =
        reads <- reads + 1
        get r
    let write r v =
        writes <- writes + 1
        put r v
    let reset () =
        writes <- 0
        reads <- 0
        put sklDispIoCrTxBmuCr0 0
        for p = 0 to 4 do
            put (sklDdiBufCtlReg p) 0x80000006
            for i = 0 to 9 do
                put (sklDdiBufTransLoReg p i) 0
                put (sklDdiBufTransHiReg p i) 0
    // Table bounds & entry selection
    let boundsOk =
        sklSkuOf 0x1916 = 1 && sklSkuOf 0x191E = 2 && sklSkuOf 0x1912 = 0 &&
        sklDdiBufTransCount 1 0 0 = 9 && sklDdiBufTransCount 1 1 0 = 10 &&
        sklDdiBufTransCount 1 1 1 = 9 && sklDdiBufTransCount 1 1 4 = 10 &&
        sklDdiBufTransCount 1 2 1 = 11 && sklDdiBufTransCount 3 0 0 = 0 &&
        sklDdiBufTransCount 0 3 0 = 0 && sklDdiBufTransCount 0 0 5 = 0 &&
        sklDdiBufTransLevel 1 1 0 3 0 = 9 && sklDdiBufTransLevel 1 1 1 3 0 = -1 &&
        sklDdiBufTransLevel 1 0 0 3 0 = -1 && sklDdiBufTransLevel 1 0 1 2 1 = 8 &&
        sklDdiBufTransLevel 1 2 1 0 0 = -1 && sklDdiBufTransLevel 1 0 0 2 2 = -1
    let struct (okDp0, dp0t1, dp0t2, dp0ib) = sklDdiBufTransEntry 1 0 0 0
    let struct (okDp8, dp8t1, dp8t2, dp8ib) = sklDdiBufTransEntry 1 0 1 8
    let struct (badDp9, _, _, _) = sklDdiBufTransEntry 1 0 0 9
    let struct (okEdp9, edp9t1, edp9t2, edp9ib) = sklDdiBufTransEntry 1 1 0 9
    let struct (badEdp9B, _, _, _) = sklDdiBufTransEntry 1 1 1 9
    let struct (okHdmi, ht1, ht2, hib) = sklDdiBufTransEntry 1 2 1 sklHdmiDefaultEntry
    let struct (okYHdmi, yht1, yht2, yhib) = sklDdiBufTransEntry 2 2 1 sklHdmiDefaultEntry
    let entryOk =
        okDp0 && dp0t1 = 0x0000201B && dp0t2 = 0x000000A2 && dp0ib = 0 &&
        okDp8 && dp8t1 = 0x80005012 && dp8t2 = 0x000000C0 && dp8ib = 1 &&
        not badDp9 &&
        okEdp9 && edp9t1 = 0x00000018 && edp9t2 = 0x000000DF && edp9ib = 0 &&
        not badEdp9B &&
        okHdmi && ht1 = 0x80003015 && ht2 = 0x000000CD && hib = 1 &&
        okYHdmi && yht1 = 0x80003015 && yht2 = 0x000000C0 && yhib = 3
    // Prepare DP on port A (9 slots) vs eDP on port A (10 slots) vs HDMI on port B (slot 9).
    reset ()
    let prepDpOk = sklDdiBufTransPrepare 0 1 0 0 write
    let prepDpWrites = writes
    let prepDpCheck = get (sklDdiBufTransLoReg 0 0) = 0x0000201B && get (sklDdiBufTransLoReg 0 9) = 0
    reset ()
    let prepEdpOk = sklDdiBufTransPrepare 0 1 1 0 write
    let prepEdpWrites = writes
    let prepEdpCheck = get (sklDdiBufTransLoReg 0 9) = 0x00000018 && get (sklDdiBufTransHiReg 0 9) = 0x000000DF
    reset ()
    let prepHdmiOk = sklDdiBufTransPrepare 1 1 2 0 write
    let prepHdmiWrites = writes
    let prepHdmiCheck = get (sklDdiBufTransLoReg 1 9) = 0x80003015 && get (sklDdiBufTransHiReg 1 9) = 0x000000CD
    reset ()
    let prepBadOk = sklDdiBufTransPrepare 1 1 2 2 write
    let prepBadWrites = writes
    // Signal levels: DP updates DDI_BUF_CTL bits 27:24 + iboost (mirroring PORT_E for 4-lane PORT_A).
    reset ()
    let sigDpOk = sklDdiBufTransSetSignalLevels 0 1 0 4 8 0 read write
    let bmuDp = get sklDispIoCrTxBmuCr0
    let sigDpCheck =
        sigDpOk &&
        (get (sklDdiBufCtlReg 0) &&& sklDdiBufEmpMask) = (8 <<< 24) &&
        (bmuDp &&& sklBalanceLegMask 0) = (1 <<< sklBalanceLegShift 0) &&
        (bmuDp &&& sklBalanceLegMask 4) = (1 <<< sklBalanceLegShift 4) &&
        (bmuDp &&& (sklBalanceLegDisable 0 ||| sklBalanceLegDisable 4)) = 0
    // Signal levels: level with iboost = 0 sets BALANCE_LEG_DISABLE.
    reset ()
    let sigDisOk = sklDdiBufTransSetSignalLevels 0 1 0 2 0 0 read write
    let bmuDis = get sklDispIoCrTxBmuCr0
    let sigDisCheck =
        sigDisOk &&
        (get (sklDdiBufCtlReg 0) &&& sklDdiBufEmpMask) = 0 &&
        (bmuDis &&& sklBalanceLegDisable 0) <> 0 &&
        (bmuDis &&& sklBalanceLegDisable 4) = 0
    // Signal levels: HDMI updates slot 9 + iboost and leaves DDI_BUF_CTL untouched.
    reset ()
    put (sklDdiBufCtlReg 1) 0x80000000
    let sigHdmiOk = sklDdiBufTransSetSignalLevels 1 2 2 4 8 0 read write
    let bmuHdmi = get sklDispIoCrTxBmuCr0
    let sigHdmiCheck =
        sigHdmiOk &&
        get (sklDdiBufCtlReg 1) = 0x80000000 &&
        get (sklDdiBufTransLoReg 1 9) = 0x80003015 &&
        get (sklDdiBufTransHiReg 1 9) = 0x000000C0 &&
        (bmuHdmi &&& sklBalanceLegMask 1) = (3 <<< sklBalanceLegShift 1)
    // Reject invalid lanes / iboost / level / MMIO read failure with zero writes.
    reset ()
    let r1 = sklDdiBufTransSetSignalLevels 1 1 0 3 0 0 read write
    let r2 = sklDdiBufTransSetSignalLevels 1 1 0 2 9 0 read write
    let r3 = sklDdiBufTransSetSignalLevels 1 1 0 2 0 5 read write
    let r4 = sklDdiBufTransSetIboost 1 1 2 (fun _ -> -1) write
    let rejectOk = not r1 && not r2 && not r3 && not r4 && writes = 0
    boundsOk && entryOk &&
    prepDpOk && prepDpWrites = 18 && prepDpCheck &&
    prepEdpOk && prepEdpWrites = 20 && prepEdpCheck &&
    prepHdmiOk && prepHdmiWrites = 2 && prepHdmiCheck &&
    not prepBadOk && prepBadWrites = 0 &&
    sigDpCheck && sigDisCheck && sigHdmiCheck && rejectOk

// Wave 4: SKL/KBL CDCLK_CTL + LCPLL1 transition (Wa Display #1183) step ordering and rollback.
let checkSklCdclkWa1183 (bank: int[]) =
    let get r = bank.[r / 4]
    let put r v = bank.[r / 4] <- v
    let logReg = Array.zeroCreate<int> 64
    let logVal = Array.zeroCreate<int> 64
    let mutable logLen = 0
    let mutable reads = 0
    let mutable writes = 0
    let mutable pcodeCalls = 0
    let mutable faultMode = 0
    // faultMode:
    // 0 = OK
    // 1 = PCU prepare fails (zero MMIO)
    // 2 = DPLL0 disable lock-clear timeout
    // 3 = CDCLK_CTL override posting-read returns -1
    // 4 = CDCLK_CTL override write dropped
    // 5 = DPLL0 enable lock timeout
    // 6 = post-write CDCLK_CTL posting-read returns -1
    // 7 = PCU commit (finish) fails
    let record tag value =
        if logLen < logReg.Length then
            logReg.[logLen] <- tag
            logVal.[logLen] <- value
            logLen <- logLen + 1
    let reset (initCtl: int) (initCtrl1: int) (initLcpll: int) (fm: int) =
        logLen <- 0
        reads <- 0
        writes <- 0
        pcodeCalls <- 0
        faultMode <- fm
        put sklRegCdclkCtl initCtl
        put sklRegDpllCtrl1 initCtrl1
        put sklRegLcpll1Ctl initLcpll
    let read r =
        reads <- reads + 1
        if faultMode = 3 && r = sklRegCdclkCtl && writes = 2 then -1
        elif faultMode = 6 && r = sklRegCdclkCtl && writes = 7 then -1
        else get r
    let write r v =
        writes <- writes + 1
        record r v
        if faultMode = 4 && r = sklRegCdclkCtl && writes = 2 then ()
        else put r v
    let pcode cmd data =
        pcodeCalls <- pcodeCalls + 1
        record cmd data
        if cmd <> sklPcodeCdclkControl then -1
        elif data = sklCdclkPrepareForChange then
            if faultMode = 1 then -1 else sklCdclkReadyForChange
        elif faultMode = 7 then -1
        else data
    let delay _ =
        if faultMode <> 2 && faultMode <> 5 then
            let cur = get sklRegLcpll1Ctl
            if (cur &&& sklLcpllPllEnable) <> 0 then
                put sklRegLcpll1Ctl (cur ||| sklLcpllPllLock)
            else
                put sklRegLcpll1Ctl (cur &&& ~~~sklLcpllPllLock)

    // 1. Cold-core: curVco = 0 -> 8.1 GHz, 337.5 MHz (exact WA #1183 sequence).
    let initCtl0 = 0x00100000
    let initCtrl1_0 = 0x00000840 // unrelated DPLL1 bits must be preserved
    reset initCtl0 initCtrl1_0 0 0
    let struct (cOk, cVolt) = sklSetCdclk 0 337500 read write pcode delay
    let wantFreq = sklCdclkCtlVal sklCdclkVco8100 337500
    let wantCtl = (initCtl0 &&& ~~~sklCdclkCtlMask) ||| wantFreq
    let coldOk =
        cOk && cVolt = 0 && logLen = 9 &&
        logReg.[0] = sklPcodeCdclkControl && logVal.[0] = sklCdclkPrepareForChange &&
        logReg.[1] = sklRegCdclkCtl && logVal.[1] = wantCtl &&
        logReg.[2] = sklRegCdclkCtl && logVal.[2] = (wantCtl ||| sklCdclkDivmuxCdOverride) &&
        logReg.[3] = sklRegDpllCtrl1 && logVal.[3] = (initCtrl1_0 ||| 0x5) &&
        logReg.[4] = sklRegLcpll1Ctl && logVal.[4] = sklLcpllPllEnable &&
        logReg.[5] = sklRegCdclkCtl && logVal.[5] = ((initCtl0 &&& ~~~sklCdclkCtlMask) ||| sklCdclkDivmuxCdOverride) &&
        logReg.[6] = sklRegCdclkCtl && logVal.[6] = (wantCtl ||| sklCdclkDivmuxCdOverride) &&
        logReg.[7] = sklRegCdclkCtl && logVal.[7] = wantCtl &&
        logReg.[8] = sklPcodeCdclkControl && logVal.[8] = 0 &&
        get sklRegCdclkCtl = wantCtl &&
        (get sklRegCdclkCtl &&& sklCdclkDivmuxCdOverride) = 0 &&
        get sklRegDpllCtrl1 = (initCtrl1_0 ||| 0x5) &&
        get sklRegLcpll1Ctl = (sklLcpllPllEnable ||| sklLcpllPllLock)

    // 2. Warm same-VCO: 8.1 GHz 337.5 -> 540 MHz (no DPLL0 disable/enable, no pre-write).
    reset wantCtl (initCtrl1_0 ||| 0x5) (sklLcpllPllEnable ||| sklLcpllPllLock) 0
    let struct (wOk, wVolt) = sklSetCdclk sklCdclkVco8100 540000 read write pcode delay
    let want540 = (initCtl0 &&& ~~~sklCdclkCtlMask) ||| sklCdclkCtlVal sklCdclkVco8100 540000
    let warmOk =
        wOk && wVolt = 2 && logLen = 6 &&
        logReg.[0] = sklPcodeCdclkControl && logVal.[0] = sklCdclkPrepareForChange &&
        logReg.[1] = sklRegCdclkCtl && logVal.[1] = (wantCtl ||| sklCdclkDivmuxCdOverride) &&
        logReg.[2] = sklRegCdclkCtl && logVal.[2] = ((initCtl0 &&& ~~~sklCdclkCtlMask) ||| sklCdclkDivmuxCdOverride) &&
        logReg.[3] = sklRegCdclkCtl && logVal.[3] = (want540 ||| sklCdclkDivmuxCdOverride) &&
        logReg.[4] = sklRegCdclkCtl && logVal.[4] = want540 &&
        logReg.[5] = sklPcodeCdclkControl && logVal.[5] = 2 &&
        get sklRegCdclkCtl = want540

    // 3. Cross-VCO (KBL): 8.1 GHz -> 8.64 GHz, 617.143 MHz (disable DPLL0, then re-enable with LINK_RATE_1080).
    reset want540 (initCtrl1_0 ||| 0x5) (sklLcpllPllEnable ||| sklLcpllPllLock) 0
    let struct (xOk, xVolt) = sklSetCdclkVco sklCdclkVco8100 sklCdclkVco8640 617143 read write pcode delay
    let want617 = (initCtl0 &&& ~~~sklCdclkCtlMask) ||| sklCdclkCtlVal sklCdclkVco8640 617143
    let crossOk =
        xOk && xVolt = 3 && logLen = 10 &&
        logReg.[0] = sklPcodeCdclkControl && logVal.[0] = sklCdclkPrepareForChange &&
        logReg.[1] = sklRegLcpll1Ctl && (logVal.[1] &&& sklLcpllPllEnable) = 0 &&
        logReg.[2] = sklRegCdclkCtl && logVal.[2] = want617 &&
        logReg.[3] = sklRegCdclkCtl && logVal.[3] = (want617 ||| sklCdclkDivmuxCdOverride) &&
        logReg.[4] = sklRegDpllCtrl1 && logVal.[4] = (initCtrl1_0 ||| 0x9) &&
        logReg.[5] = sklRegLcpll1Ctl && (logVal.[5] &&& sklLcpllPllEnable) <> 0 &&
        logReg.[6] = sklRegCdclkCtl && (logVal.[6] &&& sklCdclkDivmuxCdOverride) <> 0 &&
        logReg.[7] = sklRegCdclkCtl && logVal.[7] = (want617 ||| sklCdclkDivmuxCdOverride) &&
        logReg.[8] = sklRegCdclkCtl && logVal.[8] = want617 &&
        logReg.[9] = sklPcodeCdclkControl && logVal.[9] = 3

    // 4. SKL WA#1183 rejects 8.64 GHz freqs and invalid curVco with zero MMIO & zero pcode calls.
    reset initCtl0 initCtrl1_0 0 0
    let struct (rj1, _) = sklSetCdclk 0 308571 read write pcode delay
    let struct (rj2, _) = sklSetCdclk 0 617143 read write pcode delay
    let struct (rj3, _) = sklSetCdclkVco 9999999 sklCdclkVco8100 337500 read write pcode delay
    let rejectOk = not rj1 && not rj2 && not rj3 && reads = 0 && writes = 0 && pcodeCalls = 0

    // 5. Error & rollback paths: CDCLK_DIVMUX_CD_OVERRIDE must never remain stuck high.
    reset initCtl0 initCtrl1_0 0 1
    let struct (f1, _) = sklSetCdclk 0 337500 read write pcode delay
    let f1Ok = not f1 && reads = 0 && writes = 0

    reset initCtl0 (initCtrl1_0 ||| 0x5) (sklLcpllPllEnable ||| sklLcpllPllLock) 2
    let struct (f2, _) = sklSetCdclkVco sklCdclkVco8100 sklCdclkVco8640 617143 read write pcode delay
    let f2Ok = not f2 && get sklRegCdclkCtl = initCtl0

    reset initCtl0 initCtrl1_0 0 3
    let struct (f3, _) = sklSetCdclk 0 337500 read write pcode delay
    let f3Ok = not f3 && get sklRegCdclkCtl = initCtl0 && get sklRegLcpll1Ctl = 0 && get sklRegDpllCtrl1 = initCtrl1_0

    reset initCtl0 initCtrl1_0 0 4
    let struct (f4, _) = sklSetCdclk 0 337500 read write pcode delay
    let f4Ok = not f4 && get sklRegCdclkCtl = initCtl0 && get sklRegLcpll1Ctl = 0 && get sklRegDpllCtrl1 = initCtrl1_0

    reset initCtl0 initCtrl1_0 0 5
    let struct (f5, _) = sklSetCdclk 0 337500 read write pcode delay
    let f5Ok = not f5 && get sklRegCdclkCtl = initCtl0 && get sklRegLcpll1Ctl = 0 && get sklRegDpllCtrl1 = initCtrl1_0

    reset initCtl0 initCtrl1_0 0 6
    let struct (f6, _) = sklSetCdclk 0 337500 read write pcode delay
    let f6Ok = not f6 && get sklRegCdclkCtl = initCtl0 && get sklRegLcpll1Ctl = 0 && get sklRegDpllCtrl1 = initCtrl1_0

    reset initCtl0 initCtrl1_0 0 7
    let struct (f7, _) = sklSetCdclk 0 337500 read write pcode delay
    let f7Ok = not f7 && get sklRegCdclkCtl = initCtl0 && get sklRegLcpll1Ctl = 0 && get sklRegDpllCtrl1 = initCtrl1_0

    coldOk && warmOk && crossOk && rejectOk && f1Ok && f2Ok && f3Ok && f4Ok && f5Ok && f6Ok && f7Ok

// Wave 4: KBL/AML/CFL/WHL/CML DP DDI_BUF_TRANS selection vs SKL (eDP/HDMI shared).
let checkKblBufTrans (bank: int[]) =
    let get r = bank.[r / 4]
    let put r v = bank.[r / 4] <- v
    let read r = get r
    let write r v = put r v
    let idOk =
        not (sklIsKblBufTrans 0x1912) && not (sklIsKblBufTrans 0x1916) && not (sklIsKblBufTrans 0x191E) &&
        sklIsKblBufTrans 0x5912 && sklIsKblBufTrans 0x5916 && sklIsKblBufTrans 0x591E &&
        sklIsKblBufTrans 0x87C0 && sklIsKblBufTrans 0x87CA &&
        sklIsKblBufTrans 0x3E9B && sklIsKblBufTrans 0x9B41 &&
        not (sklIsKblBufTrans 0x9A49) && not (sklIsKblBufTrans 0x4680) && not (sklIsKblBufTrans 0x56A0)
    // Distinguishing DP entries (verified verbatim against Linux v7.0 intel_ddi_buf_trans.c).
    let struct (okH, ht1, ht2, hib) = sklDdiBufTransEntryFor true 0 0 1 7
    let struct (okSH, _, sht2, _) = sklDdiBufTransEntryFor false 0 0 1 7
    let struct (okU0, _, u0t2, _) = sklDdiBufTransEntryFor true 1 0 1 0
    let struct (okU2, _, _, u2ib) = sklDdiBufTransEntryFor true 1 0 1 2
    let struct (okU7, _, u7t2, _) = sklDdiBufTransEntryFor true 1 0 1 7
    let struct (okSU2, _, _, su2ib) = sklDdiBufTransEntryFor false 1 0 1 2
    let struct (okY0, y0t1, y0t2, _) = sklDdiBufTransEntryFor true 2 0 1 0
    let struct (okY3, y3t1, _, _) = sklDdiBufTransEntryFor true 2 0 1 3
    let struct (okY7, y7t1, y7t2, _) = sklDdiBufTransEntryFor true 2 0 1 7
    let dpDiffOk =
        okH && ht1 = 0x00002016 && ht2 = 0x00000097 && hib = 0 && okSH && sht2 = 0x000000DF &&
        okU0 && u0t2 = 0x000000A1 && okU2 && u2ib = 3 && okSU2 && su2ib = 1 &&
        okU7 && u7t2 = 0x0000004F &&
        okY0 && y0t1 = 0x00001017 && y0t2 = 0x000000A1 &&
        okY3 && y3t1 = 0x8000800F &&
        okY7 && y7t1 = 0x00001017 && y7t2 = 0x0000004C
    // eDP and HDMI tables must be identical between SKL and KBL for all SKUs.
    let mutable sharedOk = true
    for sku = 0 to 2 do
        for kind = 1 to 2 do
            let n = sklDdiBufTransCount sku kind 0
            for lv = 0 to n - 1 do
                let a = sklDdiBufTransEntryFor false sku kind 0 lv
                let b = sklDdiBufTransEntryFor true sku kind 0 lv
                if a <> b then sharedOk <- false
    // MMIO check: KBL-U DP prepare + signal level 2 sets iboost = 3 on port B.
    put sklDispIoCrTxBmuCr0 0
    put (sklDdiBufCtlReg 1) 0x80000002
    let prepOk = sklDdiBufTransPrepareFor true 1 1 0 0 write
    let sigOk = sklDdiBufTransSetSignalLevelsFor true 1 1 0 2 2 0 read write
    let mmioOk =
        prepOk && sigOk &&
        get (sklDdiBufTransHiReg 1 0) = 0x000000A1 &&
        get (sklDdiBufTransHiReg 1 7) = 0x0000004F &&
        (get (sklDdiBufCtlReg 1) &&& sklDdiBufEmpMask) = (2 <<< 24) &&
        (get sklDispIoCrTxBmuCr0 &&& sklBalanceLegMask 1) = (3 <<< sklBalanceLegShift 1)
    idOk && dpDiffOk && sharedOk && mmioOk

// Wave 4: Deterministic pipe A (eDP) + pipe B/C (HDMI/DP) dual/triple-pipe modeset check.
let checkDualPipeModeset (bank: int[]) =
    let get r = bank.[r / 4]
    let put r v = bank.[r / 4] <- v
    let read r = get r
    let clear () =
        for i = 0 to bank.Length - 1 do bank.[i] <- 0
    // Verify sklFuncCtl pre-TGL port/input encoding (Port C != TGL encoding, Port D != Port C).
    let funcOk =
        sklFuncCtl 0 0 2 2 3 = 0x02030002 &&
        sklFuncCtl 1 0 2 2 0 = 0x02005002 &&
        sklFuncCtl 2 0 2 2 0 = 0x02006002 &&
        sklFuncCtl 1 1 0 0 0 = 0x10000000 &&
        sklFuncCtl 1 2 0 0 0 = 0x20000000 &&
        sklFuncCtl 2 3 2 2 3 = 0x32030002 &&
        sklFuncCtl 2 3 2 3 0 = -1 &&
        sklFuncCtl 3 1 0 0 0 = -1
    // Helper: program one SKL/KBL pipe (A eDP or B/C HDMI/DP) and verify DDB/WM/PLL/route/plane.
    let runScenario mask w0 w1 w2 p1Port p1Mode p1Pll p2Port p2Mode p2Pll =
        clear ()
        let mutable ok = true
        let mutable sumBlocks = 0
        let starts = Array.zeroCreate<int> 3
        let ends = Array.zeroCreate<int> 3
        let mutable cnt = 0
        let mutDpllCtrl1 =
            sklDpllCtrl1Dp 0 270000 false |||
            (if p1Pll > 0 then (if p1Mode = 2 then sklDpllCtrl1Dp p1Pll 270000 false else sklDpllCtrl1Hdmi p1Pll) else 0) |||
            (if p2Pll > 0 then (if p2Mode = 2 then sklDpllCtrl1Dp p2Pll 540000 false else sklDpllCtrl1Hdmi p2Pll) else 0)
        put sklRegDpllCtrl1 mutDpllCtrl1
        let mutable ctrl2 = sklDpllCtrl2Port 0 0
        if (mask &&& 2) <> 0 then ctrl2 <- ctrl2 ||| sklDpllCtrl2Port p1Port p1Pll
        if (mask &&& 4) <> 0 then ctrl2 <- ctrl2 ||| sklDpllCtrl2Port p2Port p2Pll
        put 0x6C05C ctrl2
        put 0x6C060 (1 ||| (if p1Pll > 0 then 1 <<< (p1Pll * 8) else 0) ||| (if p2Pll > 0 then 1 <<< (p2Pll * 8) else 0))
        // HDMI must never use DPLL0.
        if (mask &&& 2) <> 0 && p1Mode = 0 && p1Pll = 0 then ok <- false
        if (mask &&& 4) <> 0 && p2Mode = 0 && p2Pll = 0 then ok <- false
        for p = 0 to 2 do
            if (mask &&& (1 <<< p)) <> 0 then
                let w = if p = 0 then w0 elif p = 1 then w1 else w2
                let h = if w >= 2560 then 1440 elif w >= 1920 then 1080 else 720
                let clk = if w >= 2560 then 241500 elif w >= 1920 then 148500 else 74250
                let struct (ps, pe, cs, ce) = sklDdbPartition p mask w0 w1 w2
                let pb = sklBufCfg ps pe
                let cb = sklBufCfg cs ce
                let wm = sklWmEncode true 1 (sklWmBlocks w clk 0) (pe - ps)
                if ps % sklDdbAlign <> 0 || ce % sklDdbAlign <> 0 || ce - cs <> sklCursorBlocks ||
                   pb < 0 || cb < 0 || wm = 0 then ok <- false
                starts.[cnt] <- ps
                ends.[cnt] <- ce
                cnt <- cnt + 1
                sumBlocks <- sumBlocks + (ce - ps)
                let surf = 0x200000 + p * 0x1000000
                let pitch = ((w * 4 + 63) / 64) * 64
                let d = p * 0x1000
                put (0x7027C + d) pb
                put (0x7017C + d) cb
                put (0x70240 + d) wm
                put (0x70180 + d) 0x84000000
                put (0x70188 + d) (pitch / 64)
                put (0x70190 + d) (((h - 1) <<< 16) ||| (w - 1))
                put (0x7019C + d) surf
                put (0x701AC + d) surf
                if p = 0 then
                    put 0x7F008 0xC0000000
                    put 0x6F400 (0x80000000 ||| sklFuncCtl 0 0 2 2 3)
                    put 0x64000 0x80000002
                    put 0x64040 0x80040300
                else
                    let port = if p = 1 then p1Port else p2Port
                    let mode = if p = 1 then p1Mode else p2Mode
                    let fc = sklFuncCtl p port mode 2 0
                    put (0x70008 + d) 0xC0000000
                    put (0x60400 + d) (0x80000000 ||| fc)
                    put (0x46140 + p * 4) ((port + 1) <<< 29)
                    put (0x64000 + port * 256) (if mode = 2 then 0x80000002 else 0x80000000)
                    put (0x64040 + port * 256) (if mode = 2 then 0x80040300 else 0)
                    match externalRoute p read with
                    | Some (struct (rp, rm)) -> if rp <> port || rm <> mode then ok <- false
                    | None -> ok <- false
                match readPlane 0x5916 9 p 0x4000000L read with
                | Some (struct (rs, rw, rh, rp)) ->
                    if rs <> surf || rw <> w || rh <> h || rp <> pitch then ok <- false
                | None -> ok <- false
        for i = 0 to cnt - 1 do
            for j = i + 1 to cnt - 1 do
                if starts.[i] < ends.[j] && starts.[j] < ends.[i] then ok <- false
        ok && sumBlocks = sklDdbSize
    let s1 = runScenario 3 1920 1920 0 1 0 1 0 0 0       // eDP (A) + HDMI (B, DPLL1)
    let s2 = runScenario 5 1920 0 2560 0 0 0 3 2 2       // eDP (A) + DP (D, pipe C, DPLL2)
    let s3 = runScenario 7 1920 1920 1280 1 0 1 2 2 2    // eDP (A) + HDMI (B, DPLL1) + DP (C, DPLL2)
    funcOk && s1 && s2 && s3

// Wave 5: TRANSCODER_EDP dispatch, KBL/CFL/CML 8.64 GHz VCO decode, and CFL/WHL/CML SKU IDs.
let checkEdpTransAndVco () =
    // sklEdpTransPipe: bit 31 must be set; bits 14:12 = 0/4 -> A, 5 -> B, 6 -> C; others -> -1.
    let edpPipeOk =
        sklEdpTransPipe 0x82000002 = 0 &&
        sklEdpTransPipe 0x82004002 = 0 &&
        sklEdpTransPipe 0x82005006 = 1 &&
        sklEdpTransPipe 0x82006002 = 2 &&
        sklEdpTransPipe 0x02000002 = -1 &&
        sklEdpTransPipe 0x02005002 = -1 &&
        sklEdpTransPipe 0x82001002 = -1 &&
        sklEdpTransPipe 0x82002002 = -1 &&
        sklEdpTransPipe 0x82003002 = -1 &&
        sklEdpTransPipe 0x82007002 = -1
    // Register dispatch: TRANSCODER_EDP always targets 0x6F000 / 0x7F008 regardless of pipe A/B/C.
    let mutable regOk = true
    for p = 0 to 2 do
        if sklTransBase true p <> 0x6F000 ||
           sklTransConfReg true p <> 0x7F008 ||
           sklTransReg true p 0x60000 <> 0x6F000 ||
           sklTransReg true p 0x6000C <> 0x6F00C ||
           sklTransReg true p 0x60028 <> 0x6F028 ||
           sklTransReg true p 0x60030 <> 0x6F030 ||
           sklTransReg true p 0x60034 <> 0x6F034 ||
           sklTransReg true p 0x60040 <> 0x6F040 ||
           sklTransReg true p 0x60044 <> 0x6F044 ||
           sklTransReg true p 0x60200 <> 0x6F200 ||
           sklTransReg true p 0x60400 <> 0x6F400 ||
           sklTransReg true p 0x60404 <> 0x6F404 ||
           sklTransReg true p 0x60410 <> 0x6F410 ||
           sklTransBase false p <> (0x60000 + p * 0x1000) ||
           sklTransConfReg false p <> (0x70008 + p * 0x1000) ||
           sklTransReg false p 0x60400 <> (0x60400 + p * 0x1000) ||
           sklTransReg false p 0x60200 <> (0x60200 + p * 0x1000) then
            regOk <- false
    // DPLL0 link rate code -> VCO kHz (0..3 -> 8.1 GHz, 4..5 -> 8.64 GHz, else 0) + CDCLK decode.
    let vcoOk =
        sklDpll0VcoOfRate 0 = sklCdclkVco8100 &&
        sklDpll0VcoOfRate 1 = sklCdclkVco8100 &&
        sklDpll0VcoOfRate 2 = sklCdclkVco8100 &&
        sklDpll0VcoOfRate 3 = sklCdclkVco8100 &&
        sklDpll0VcoOfRate 4 = sklCdclkVco8640 &&
        sklDpll0VcoOfRate 5 = sklCdclkVco8640 &&
        sklDpll0VcoOfRate 6 = 0 &&
        sklDpll0VcoOfRate 7 = 0 &&
        sklDpll0VcoOfRate -1 = 0 &&
        sklCdclkFromSel (sklDpll0VcoOfRate 4) 0 = 432000 &&
        sklCdclkFromSel (sklDpll0VcoOfRate 4) 1 = 540000 &&
        sklCdclkFromSel (sklDpll0VcoOfRate 4) 2 = 308571 &&
        sklCdclkFromSel (sklDpll0VcoOfRate 5) 3 = 617143 &&
        sklCdclkFromSel (sklDpll0VcoOfRate 2) 0 = 450000 &&
        sklCdclkFromSel (sklDpll0VcoOfRate 2) 1 = 540000 &&
        sklCdclkFromSel (sklDpll0VcoOfRate 2) 2 = 337500 &&
        sklCdclkFromSel (sklDpll0VcoOfRate 2) 3 = 675000
    // Expanded sklSkuOf: WHL-U, CFL-U, CML-U -> 1 (ULT); AML -> 2 (ULX); H/S/unknown -> 0.
    let mutable skuOk = true
    let ultIds =
        [| 0x1906; 0x1916; 0x1926; 0x5906; 0x5916; 0x5927
           0x3EA0; 0x3EA1; 0x3EA2; 0x3EA3; 0x3EA4
           0x3EA5; 0x3EA6; 0x3EA7; 0x3EA8; 0x3EA9
           0x9B21; 0x9B41; 0x9BAA; 0x9BAC; 0x9BCA; 0x9BCC |]
    for i = 0 to ultIds.Length - 1 do
        if sklSkuOf ultIds.[i] <> 1 then skuOk <- false
    let ulxIds = [| 0x190E; 0x1915; 0x191E; 0x590E; 0x5915; 0x591C; 0x591E; 0x87C0; 0x87CA |]
    for i = 0 to ulxIds.Length - 1 do
        if sklSkuOf ulxIds.[i] <> 2 then skuOk <- false
    let hsIds =
        [| 0x1912; 0x191B; 0x5912; 0x5917; 0x591B
           0x3E90; 0x3E91; 0x3E92; 0x3E94; 0x3E9B; 0x3E9C
           0x9BA2; 0x9BA4; 0x9BC4; 0x9BC5; 0x9BC8; 0x9BE6; 0x9BF6
           0x9A49; 0x4680; 0x56A0; 0xFFFF; 0 |]
    for i = 0 to hsIds.Length - 1 do
        if sklSkuOf hsIds.[i] <> 0 then skuOk <- false
    edpPipeOk && regOk && vcoOk && skuOk

// Wave 6: Pre-TGL per-port DP_TP_CTL/STATUS vs TGL+ per-transcoder dispatch, and DDI_BUF_CTL offsets.
let checkDpTpAndDdiBuf () =
    let mutable ok = true
    // Pre-ICL / Gen9 SKL/KBL/CFL/WHL/CML ports A..E (0..4): per-port 0x64040 / 0x64044 + port * 0x100.
    for port = 0 to 4 do
        let ctl = 0x64040 + port * 0x100
        let sts = 0x64044 + port * 0x100
        let buf = 0x64000 + port * 0x100
        if sklDpTpCtlReg port <> ctl || sklDpTpStatusReg port <> sts ||
           sklDdiBufCtlReg port <> buf || ddiBufOff 9 port <> buf then
            ok <- false
        for trans = 0 to 3 do
            if dpTpCtlReg 9 port trans <> ctl || dpTpStatusReg 9 port trans <> sts then
                ok <- false
    // Gen9 out-of-range ports return -1.
    for bad in [| -1; 5; 6; 8 |] do
        if sklDpTpCtlReg bad <> -1 || sklDpTpStatusReg bad <> -1 ||
           dpTpCtlReg 9 bad 0 <> -1 || dpTpStatusReg 9 bad 0 <> -1 ||
           ddiBufOff 9 bad <> -1 then
            ok <- false
    // ICL (DisplayVer = 11) still uses per-port DP_TP_CTL/STATUS across ports A..F (0..5).
    for port = 0 to 5 do
        let ctl = 0x64040 + port * 0x100
        let sts = 0x64044 + port * 0x100
        if ddiBufOff 11 port <> 0x64000 + port * 0x100 then ok <- false
        for trans = 0 to 3 do
            if dpTpCtlReg 11 port trans <> ctl || dpTpStatusReg 11 port trans <> sts then
                ok <- false
    if dpTpCtlReg 11 6 0 <> -1 || dpTpStatusReg 11 6 0 <> -1 || ddiBufOff 11 6 <> -1 then
        ok <- false
    // TGL+/ADL/DG2 (DisplayVer = 12, 13): per-transcoder 0x60540 / 0x60544 + trans * 0x1000, ports 0..8.
    for ver in [| 12; 13 |] do
        for port = 0 to 8 do
            if ddiBufOff ver port <> 0x64000 + port * 0x100 then ok <- false
            for trans = 0 to 3 do
                if dpTpCtlReg ver port trans <> 0x60540 + trans * 0x1000 ||
                   dpTpStatusReg ver port trans <> 0x60544 + trans * 0x1000 then
                    ok <- false
        if dpTpCtlReg ver 0 -1 <> -1 || dpTpCtlReg ver 0 4 <> -1 ||
           dpTpStatusReg ver 0 -1 <> -1 || dpTpStatusReg ver 0 4 <> -1 ||
           ddiBufOff ver -1 <> -1 || ddiBufOff ver 9 <> -1 then
            ok <- false
    ok

// Wave 7: Gen9 cold-start guards, HDMI 300 MHz cap + scrambling disable,
// DDI_A_4_LANES preservation, and Gen9 audio well/register guards.
let checkGen9Wave7Guards () =
    let rawclkOk =
        // Gen9 SPT/KBP (DisplayVer < 10): fixed 24 MHz in bits 9:0, never ICP+ num/den.
        rawclkFreqVal 9 false true = 24 &&
        rawclkFreqVal 9 false false = 24 &&
        // DG2 / DG1 38.4 MHz override.
        rawclkFreqVal 13 true true = ((3 <<< 26) ||| (37 <<< 16) ||| (2 <<< 11)) &&
        rawclkFreqVal 13 true false = ((3 <<< 26) ||| (37 <<< 16) ||| (2 <<< 11)) &&
        // CNP/ICP+ (DisplayVer >= 10): 24 MHz vs 19.2 MHz num/den format.
        rawclkFreqVal 12 false true = (24 <<< 16) &&
        rawclkFreqVal 12 false false = ((19 <<< 16) ||| (1 <<< 11) ||| (4 <<< 26)) &&
        rawclkFreqVal 13 false true = (24 <<< 16) &&
        rawclkFreqVal 13 false false = ((19 <<< 16) ||| (1 <<< 11) ||| (4 <<< 26))
    let mbusOk =
        not (hasMbusInit 9) && not (hasMbusInit 10) &&
        hasMbusInit 11 && hasMbusInit 12 && hasMbusInit 13
    let chickenOk =
        not (shouldWritePipeChicken 9) &&
        shouldWritePipeChicken 10 && shouldWritePipeChicken 12 && shouldWritePipeChicken 13
    let hdmiOk =
        // Gen9 caps HDMI at 300 MHz; DVI stays 165 MHz when no HF-VSDB.
        hdmiMaxTmds 9 0 2 = 300000 &&
        hdmiMaxTmds 9 594000 2 = 300000 &&
        hdmiMaxTmds 9 600000 2 = 300000 &&
        hdmiMaxTmds 9 297000 2 = 297000 &&
        hdmiMaxTmds 9 0 3 = 165000 &&
        hdmiMaxTmds 9 340000 3 = 300000 &&
        // Gen10+ keeps HDMI 1.4 340 MHz default and caps HF-VSDB at 594 MHz.
        hdmiMaxTmds 10 0 2 = 340000 &&
        hdmiMaxTmds 12 0 2 = 340000 &&
        hdmiMaxTmds 12 600000 2 = 594000 &&
        hdmiMaxTmds 13 600000 2 = 594000 &&
        hdmiMaxTmds 12 0 3 = 165000 &&
        // HDMI 2.0 scrambling bits (bit 4 | bit 0) disabled on Gen9, enabled on Gen10+ HDMI only.
        hdmiScrambleBits 9 true true = 0 &&
        hdmiScrambleBits 9 true false = 0 &&
        hdmiScrambleBits 9 false true = 0 &&
        hdmiScrambleBits 10 true true = 0x11 &&
        hdmiScrambleBits 12 true true = 0x11 &&
        hdmiScrambleBits 13 true true = 0x11 &&
        hdmiScrambleBits 12 true false = 0 &&
        hdmiScrambleBits 12 false true = 0
    let a4LanesOk =
        // Port A on Gen9 preserves DDI_A_4_LANES (bit 4) when firmware set it.
        ddiBufCtrlVal 9 0 true 4 0x80000016 (2 <<< 24) 0 = (0x80000016 ||| (2 <<< 24)) &&
        ddiBufCtrlVal 9 0 true 2 0x00000010 0 0 = 0x80000012 &&
        ddiBufCtrlVal 9 0 true 2 0x00000000 0 0 = 0x80000002 &&
        ddiBufCtrlVal 9 0 true 4 -1 0 0 = 0x80000006 &&
        // Port B..D never inherit bit 4 from curVal.
        ddiBufCtrlVal 9 1 true 4 0x00000010 0 0 = 0x80000006 &&
        ddiBufCtrlVal 9 2 false 4 0x00000010 0 0 = 0x80000000 &&
        // Gen12+ port A does not copy reserved bit 4.
        ddiBufCtrlVal 12 0 true 4 0x00000010 0 0x40 = 0x80000046
    let audioOk =
        // pwTgl (1) -> PW_3 (2); pwXelpd (2) / pwSkl (3) -> PW_2 (1).
        audioPowerWellIdx 1 = 2 &&
        audioPowerWellIdx 2 = 1 &&
        audioPowerWellIdx 3 = 1 &&
        // AUD_FREQ_CNTRL: Gen12+ uses audFreqGen12Val; Gen9 preserves BIOS value (skips -1).
        audioFreqCntrlVal 9 0x00000004 = 0x00000004 &&
        audioFreqCntrlVal 9 0 = 0 &&
        audioFreqCntrlVal 9 -1 = -1 &&
        audioFreqCntrlVal 12 0x00000004 = audFreqGen12Val &&
        audioFreqCntrlVal 13 -1 = audFreqGen12Val &&
        // AUD_PIN_BUF_CTL is Gen12+ only.
        not (audioHasPinBufCtl 9) && not (audioHasPinBufCtl 11) &&
        audioHasPinBufCtl 12 && audioHasPinBufCtl 13
    rawclkOk && mbusOk && chickenOk && hdmiOk && a4LanesOk && audioOk

// Wave 8: CNP/CMP PCH rawclk & GMBUS pin split, DDI_A_4_LANES max-lanes & iboost PORT_E mirror,
// and Gen9 HDMI audio pixel-clock index / N / AUD_CFG / AUD_FREQ_CNTRL capture gating.
let checkGen9Wave8 (bank: int[]) =
    let get r = bank.[r / 4]
    let put r v = bank.[r / 4] <- v
    let read r = get r
    let write r v = put r v
    // 1. CNP/CMP PCH detection (Linux v7.0 soc/intel_pch.h); CMP-V (0xA380) stays PCH_SPT.
    let pchOk =
        pchIsCnp 0xA305 && pchIsCnp 0x9D84 && pchIsCnp 0x0284 && pchIsCnp 0x0685 &&
        not (pchIsCnp 0xA14E) && not (pchIsCnp 0x9D48) && not (pchIsCnp 0xA281) &&
        not (pchIsCnp 0xA381) && not (pchIsCnp 0xFFFF) && not (pchIsCnp 0)
    // 2. GMBUS pin mapping: SPT/KBP/CMP-V (5/4/6) vs CNP/CMP (1/2/4).
    let gmbusOk =
        sklGmbusPin false 0 = 0 && sklGmbusPin false 1 = 5 &&
        sklGmbusPin false 2 = 4 && sklGmbusPin false 3 = 6 &&
        sklGmbusPin true 0 = 0 && sklGmbusPin true 1 = 1 &&
        sklGmbusPin true 2 = 2 && sklGmbusPin true 3 = 4
    // 3. PCH_RAWCLK_FREQ: SPT/KBP=24, CNP/CMP=DIV<<16 | DEN(4)<<26 (no NUM bit 11), ICP+=with bit 11.
    let rawclkOk =
        rawclkFreqValPch 9 false false true = 24 &&
        rawclkFreqValPch 9 false false false = 24 &&
        rawclkFreqValPch 9 true false true = (24 <<< 16) &&
        rawclkFreqValPch 9 true false false = ((19 <<< 16) ||| (4 <<< 26)) &&
        (rawclkFreqValPch 9 true false false &&& (1 <<< 11)) = 0 &&
        rawclkFreqValPch 12 false false true = (24 <<< 16) &&
        rawclkFreqValPch 12 false false false = ((19 <<< 16) ||| (1 <<< 11) ||| (4 <<< 26)) &&
        rawclkFreqValPch 13 true true false = ((3 <<< 26) ||| (37 <<< 16) ||| (2 <<< 11))
    // 4. DDI_A_4_LANES max-lanes propagation and PORT_E iboost mirroring on 2-lane link.
    let maxLanesOk =
        sklDdiAPortMaxLanes 9 0 0x80000012 = 4 &&
        sklDdiAPortMaxLanes 9 0 0x00000010 = 4 &&
        sklDdiAPortMaxLanes 9 0 0x80000002 = 2 &&
        sklDdiAPortMaxLanes 9 0 0x00000000 = 2 &&
        sklDdiAPortMaxLanes 9 0 -1 = 2 &&
        sklDdiAPortMaxLanes 9 1 0x00000000 = 4 &&
        sklDdiAPortMaxLanes 11 0 0x00000000 = 4 &&
        sklDdiAPortMaxLanes 12 0 0x00000000 = 4
    // With DDI_A_4_LANES set in DDI_BUF_CTL_A, a 2-lane DP link still mirrors iboost to PORT_E.
    put sklDispIoCrTxBmuCr0 0
    put (sklDdiBufCtlReg 0) 0x80000012
    let mirrorOn = sklDdiBufTransSetSignalLevelsFor false 0 1 0 2 8 0 read write
    let bmuOn = get sklDispIoCrTxBmuCr0
    let mirrorOnOk =
        mirrorOn &&
        (bmuOn &&& sklBalanceLegMask 0) = (1 <<< sklBalanceLegShift 0) &&
        (bmuOn &&& sklBalanceLegMask 4) = (1 <<< sklBalanceLegShift 4) &&
        (bmuOn &&& (sklBalanceLegDisable 0 ||| sklBalanceLegDisable 4)) = 0
    // With DDI_A_4_LANES clear, a 2-lane DP link does NOT touch PORT_E balance leg.
    put sklDispIoCrTxBmuCr0 0
    put (sklDdiBufCtlReg 0) 0x80000002
    let mirrorOff = sklDdiBufTransSetSignalLevelsFor true 0 1 0 2 2 0 read write
    let bmuOff = get sklDispIoCrTxBmuCr0
    let mirrorOffOk =
        mirrorOff &&
        (bmuOff &&& sklBalanceLegMask 0) = (3 <<< sklBalanceLegShift 0) &&
        (bmuOff &&& sklBalanceLegMask 4) = 0 &&
        (bmuOff &&& sklBalanceLegDisable 4) = 0
    // MMIO read failure (-1) on DDI_BUF_CTL_A rejects with zero BMU mutation.
    put sklDispIoCrTxBmuCr0 0x123456
    let failRead = sklDdiBufTransSetSignalLevelsFor false 0 1 0 2 8 0 (fun r -> if r = sklDdiBufCtlReg 0 then -1 else get r) write
    let failReadOk = not failRead && get sklDispIoCrTxBmuCr0 = 0x123456
    // 5. Gen9 HDMI audio clock index (<= 300 MHz + 296703/297000 kHz), N/CTS, AUD_CFG, power-well capture gating.
    let clkOk =
        hdmiAudioClockIdx 25175 = 0 &&
        hdmiAudioClockIdx 25200 = 1 &&
        hdmiAudioClockIdx 27000 = 2 &&
        hdmiAudioClockIdx 27027 = 3 &&
        hdmiAudioClockIdx 54000 = 4 &&
        hdmiAudioClockIdx 54054 = 5 &&
        hdmiAudioClockIdx 74176 = 6 &&
        hdmiAudioClockIdx 74250 = 7 &&
        hdmiAudioClockIdx 148352 = 8 &&
        hdmiAudioClockIdx 148500 = 9 &&
        hdmiAudioClockIdx 296703 = 10 &&
        hdmiAudioClockIdx 297000 = 11 &&
        hdmiAudioClockIdx 593407 = 12 &&
        hdmiAudioClockIdx 594000 = 13 &&
        hdmiAudioClockIdx 300000 = 1 &&
        hdmiAudioClockIdx 0 = 1
    let nOk =
        hdmiAudioN 48000 296703 = 5824 &&
        hdmiAudioN 48000 297000 = 5120 &&
        hdmiAudioN 44100 296703 = 4459 &&
        hdmiAudioN 44100 297000 = 4704 &&
        hdmiAudioN 32000 296703 = 5824 &&
        hdmiAudioN 32000 297000 = 3072 &&
        hdmiAudioN 48000 593407 = 5824 &&
        hdmiAudioN 48000 594000 = 6144 &&
        hdmiAudioN 44100 593407 = 8918 &&
        hdmiAudioN 44100 594000 = 9408 &&
        hdmiAudioN 32000 593407 = 5824 &&
        hdmiAudioN 32000 594000 = 3072 &&
        hdmiAudioN 48000 148500 = 0 &&
        hdmiAudioN 44100 74250 = 0 &&
        hdmiAudioN 64000 297000 = 0 &&
        hdmiAudioN 96000 297000 = 10240
    // Exact integer CTS check for nominal clocks: f_tmds * N = 128 * f_audio * CTS.
    let exactCts rate tmds expectCts =
        let n = hdmiAudioN rate tmds
        n > 0 && int64 tmds * 1000L * int64 n = 128L * int64 rate * int64 expectCts
    let ctsOk =
        exactCts 48000 297000 247500 &&
        exactCts 44100 297000 247500 &&
        exactCts 32000 297000 222750 &&
        exactCts 48000 594000 594000 &&
        exactCts 44100 594000 990000 &&
        exactCts 32000 594000 445500
    // AUD_CFG encoding for 296703 / 297000 kHz (explicit N + N_PROG_ENABLE) and 148500 kHz (auto N).
    let cfg297 = hdmiAudioCfgVal (1 <<< 29) 297000 48000 297000
    let cfg296 = hdmiAudioCfgVal 0 296703 44100 296703
    let cfg148 = hdmiAudioCfgVal ((1 <<< 29) ||| (1 <<< 28)) 148500 48000 148500
    let cfgOk =
        cfg297 = ((1 <<< 28) ||| (11 <<< 16) ||| ((5120 >>> 12) <<< 20) ||| ((5120 &&& 0xFFF) <<< 4)) &&
        cfg296 = ((1 <<< 28) ||| (10 <<< 16) ||| ((4459 >>> 12) <<< 20) ||| ((4459 &&& 0xFFF) <<< 4)) &&
        cfg148 = (9 <<< 16)
    // AUD_FREQ_CNTRL capture gating across power-well transitions.
    let capOk =
        not (audioFreqCntrlShouldCapture 9 0x00000001 3) &&
        not (audioFreqCntrlShouldCapture 9 -1 3) &&
        audioFreqCntrlShouldCapture 9 0x00000005 3 &&
        not (audioFreqCntrlShouldCapture 11 0x00000005 1) &&
        audioFreqCntrlShouldCapture 11 0x00000010 1 &&
        audioFreqCntrlShouldCapture 12 0x00000000 1 &&
        audioFreqCntrlShouldCapture 13 -1 2
    pchOk && gmbusOk && rawclkOk && maxLanesOk && mirrorOnOk && mirrorOffOk && failReadOk &&
    clkOk && nOk && ctsOk && cfgOk && capOk

// Wave 9: PCH rawclk Hz + backlight PWM period helper, Gen9 pipe A audio PW_2
// ensure predicate, and HDMI/DP high-sample-rate audio N scaling + exact CTS.
let checkGen9Wave9 () =
    // 1. SFUSE_STRAP -> rawclk Hz -> backlight PWM period (guards hz <= 0 & rounding).
    let strapOk =
        rawclkIs24FromStrap 9 false false 0 &&
        rawclkIs24FromStrap 9 false false -1 &&
        not (rawclkIs24FromStrap 9 true false 0) &&
        not (rawclkIs24FromStrap 9 true false -1) &&
        rawclkIs24FromStrap 9 true false (1 <<< 8) &&
        not (rawclkIs24FromStrap 12 false false 0) &&
        not (rawclkIs24FromStrap 13 false false -1) &&
        rawclkIs24FromStrap 12 false false (1 <<< 8) &&
        rawclkIs24FromStrap 13 false true 0
    let hzOk =
        rawclkHzPch 9 false false true = 24000000 &&
        rawclkHzPch 9 false false false = 24000000 &&
        rawclkHzPch 9 true false false = 19200000 &&
        rawclkHzPch 9 true false true = 24000000 &&
        rawclkHzPch 12 false false false = 19200000 &&
        rawclkHzPch 13 false false true = 24000000 &&
        rawclkHzPch 13 false true false = 38400000
    let blcOk =
        backlightPwmPeriod 19200000 200 = 96000 &&
        backlightPwmPeriod 24000000 200 = 120000 &&
        backlightPwmPeriod 19200000 1000 = 19200 &&
        backlightPwmPeriod 24000000 1000 = 24000 &&
        backlightPwmPeriod 38400000 200 = 192000 &&
        backlightPwmPeriod 19200000 220 = 87273 &&     // DIV_ROUND_CLOSEST
        backlightPwmPeriod 24000000 0 = 120000 &&      // hz = 0 -> default 200 Hz
        backlightPwmPeriod 19200000 -50 = 96000 &&     // hz < 0 -> default 200 Hz
        backlightPwmPeriod 0 200 = 96000 &&            // rawclk <= 0 -> 19.2 MHz fallback
        backlightPwmPeriod 19200000 19200001 = 1       // clamped >= 1
    // 2. pwSkl pipe A audio requires PW_2 (idx 1) to be powered before AUD_* writes.
    let pwOk =
        audioNeedsPowerWell 3 0 &&
        not (audioNeedsPowerWell 3 1) &&
        not (audioNeedsPowerWell 3 2) &&
        not (audioNeedsPowerWell 1 0) &&
        not (audioNeedsPowerWell 2 0) &&
        audioPowerWellIdx 3 = 1 &&
        not (audioFreqCntrlShouldCapture 9 0x00000001 3) &&
        audioFreqCntrlShouldCapture 9 0x00000005 3
    // 3. High-sample-rate HDMI audio N scaling (88.2/96/176.4/192 kHz) and exact CTS:
    //    Nominal:    f_tmds * N = 128 * f_audio * CTS
    //    Fractional: (f_tmds_nom * 1000 / 1001) * N = 128 * f_audio * CTS
    let exactNom rate tmds expectN expectCts =
        let n = hdmiAudioN rate tmds
        n = expectN && int64 tmds * 1000L * int64 n = 128L * int64 rate * int64 expectCts
    let exactFrac rate tmds fracNomKHz expectN expectCts =
        let n = hdmiAudioN rate tmds
        n = expectN && int64 fracNomKHz * 1000000L * int64 n = 128L * int64 rate * int64 expectCts * 1001L
    let hiNOk =
        exactNom 88200 297000 9408 247500 &&
        exactNom 96000 297000 10240 247500 &&
        exactNom 176400 297000 18816 247500 &&
        exactNom 192000 297000 20480 247500 &&
        exactFrac 88200 296703 297000 8918 234375 &&
        exactFrac 96000 296703 297000 11648 281250 &&
        exactFrac 176400 296703 297000 17836 234375 &&
        exactFrac 192000 296703 297000 23296 281250 &&
        exactNom 88200 594000 18816 990000 &&
        exactNom 96000 594000 12288 594000 &&
        exactNom 176400 594000 37632 990000 &&
        exactNom 192000 594000 24576 594000 &&
        exactFrac 88200 593407 594000 17836 937500 &&
        exactFrac 96000 593407 594000 11648 562500 &&
        exactFrac 176400 593407 594000 35672 937500 &&
        exactFrac 192000 593407 594000 23296 562500 &&
        hdmiAudioN 96000 148500 = 0 &&
        hdmiAudioN 192000 74250 = 0
    // Verify AUD_CFG encoding for 192 kHz at 296.703 MHz (N = 23296 = 0x5B00, idx = 10, N_PROG_ENABLE).
    let cfg192 = hdmiAudioCfgVal (1 <<< 29) 296703 192000 296703
    let cfg176 = hdmiAudioCfgVal 0 297000 176400 297000
    let cfgHiOk =
        cfg192 = ((1 <<< 28) ||| (10 <<< 16) ||| ((23296 >>> 12) <<< 20) ||| ((23296 &&& 0xFFF) <<< 4)) &&
        cfg176 = ((1 <<< 28) ||| (11 <<< 16) ||| ((18816 >>> 12) <<< 20) ||| ((18816 &&& 0xFFF) <<< 4))
    strapOk && hzOk && blcOk && pwOk && hiNOk && cfgHiOk

// Wave 10: SPT/KBP vs CNP+/Gen11+ backlight register layout + packed CTL2 helpers,
// pwSkl audio power-well readiness guards, DP AUD_M_CTS_ENABLE / Maud / Naud helpers,
// and 30/36 bpp deep-color TMDS clock fallback to auto N in the 24 bpp hdmiAudioN table.
let checkGen9Wave10 () =
    // 1. Backlight register layout selection.
    let layoutOk =
        backlightLayout 9 false = blcLayoutSptPch &&
        backlightLayout 9 true = blcLayoutBxt &&
        backlightLayout 10 false = blcLayoutBxt &&
        backlightLayout 11 false = blcLayoutBxt &&
        backlightLayout 12 false = blcLayoutBxt &&
        backlightLayout 13 false = blcLayoutBxt &&
        backlightLayoutOf 0x1916 9 false = blcLayoutSptPch && // SKL-U + SPT
        backlightLayoutOf 0x5916 9 false = blcLayoutSptPch && // KBL-U + SPT/KBP
        backlightLayoutOf 0x3E9B 9 false = blcLayoutSptPch && // CFL-H + CMP-V
        backlightLayoutOf 0x3E9B 9 true = blcLayoutBxt &&     // CFL-H + CNP
        backlightLayoutOf 0x9B41 9 true = blcLayoutBxt &&     // CML-U + CMP
        backlightLayoutOf 0x0A84 9 false = blcLayoutBxt &&    // BXT
        backlightLayoutOf 0x5A84 9 false = blcLayoutBxt &&    // APL/BXT
        backlightLayoutOf 0x3184 9 false = blcLayoutBxt &&    // GLK
        backlightLayoutOf 0x3185 9 false = blcLayoutBxt &&    // GLK
        backlightLayoutOf 0x9A49 12 false = blcLayoutBxt &&   // TGL
        backlightLayoutOf 0x46A6 13 false = blcLayoutBxt &&   // ADL-P
        isGen9LpDid 0x3184 && not (isGen9LpDid 0x1916) && not (isGen9LpDid 0x87CA)
    // 2. SPT/KBP packed SBLC_PWM_PCH_CTL2 helpers.
    let sptOk =
        sptBacklightIncrement 0 = 128 &&
        sptBacklightIncrement 1 = 16 &&
        sptBacklightIncrement 0x81 = 16 &&
        sptBacklightPwmPeriod 24000000 200 16 = 7500 &&
        sptBacklightPwmPeriod 24000000 200 128 = 938 && // DIV_ROUND_CLOSEST(24M, 25600)
        sptBacklightPwmPeriod 24000000 0 16 = 7500 &&
        sptBacklightPwmPeriod 0 200 16 = 7500 &&
        sptBacklightPwmPeriod 24000000 200 0 = 938 &&
        sptBacklightPwmPeriod 24000000 1 1 = 0xFFFF &&  // clamped to 16-bit max
        sptBacklightPwmPeriod 24000000 24000001 128 = 1 &&
        sptBacklightCtl2Val 7500 3750 = ((7500 <<< 16) ||| 3750) &&
        sptBacklightCtl2Freq (sptBacklightCtl2Val 7500 3750) = 7500 &&
        sptBacklightCtl2Duty (sptBacklightCtl2Val 7500 3750) = 3750 &&
        sptBacklightCtl2Val 7500 9000 = ((7500 <<< 16) ||| 7500) && // duty clamped to period
        sptBacklightCtl2Val 7500 -1 = (7500 <<< 16) &&
        sptBacklightCtl2Val 0 50 = ((1 <<< 16) ||| 1)
    // 3. Audio power-well state & readiness guards (mdAudioOff / adSyncRate).
    let wellOk =
        not (audioWellIsOn -1 3) &&
        not (audioWellIsOn 0x00000001 3) &&  // pwSkl: only PW_1 on, PW_2 off
        audioWellIsOn 0x00000004 3 &&        // pwSkl: PW_2 state bit (bit 2) on
        not (audioWellReady -1 3) &&
        not (audioWellReady 0x00000001 3) && // pwSkl PW_2 off -> skip AUD_* writes
        audioWellReady 0x00000005 3 &&       // pwSkl PW_1 + PW_2 on -> ready
        not (audioWellIsOn 0x00000004 1) &&  // pwTgl: audio is PW_3 (bit 4)
        audioWellIsOn 0x00000010 1 &&
        not (audioWellReady -1 1) &&         // -1 rejected on all platforms
        audioWellReady 0x00000001 1 &&       // non-pwSkl relies on driver well state
        not (audioWellReady -1 2) &&
        audioWellReady 0x00000001 2 &&
        audioWellIsOn 0x00000004 2 &&        // pwXelpd: audio is PW_2 (bit 2)
        not (audioFreqCntrlShouldCapture 9 0x00000001 3) &&
        audioFreqCntrlShouldCapture 9 0x00000005 3
    // 4. DP AUD_M_CTS_ENABLE / AUD_CONFIG / Maud / Naud / disable helpers.
    let maudOk =
        dpAudioMaud 48000 162000 dpAudioNaudDefault = 4971 &&
        dpAudioMaud 48000 270000 dpAudioNaudDefault = 2983 &&
        dpAudioMaud 48000 540000 dpAudioNaudDefault = 1491 &&
        dpAudioMaud 48000 810000 dpAudioNaudDefault = 994 &&
        dpAudioMaud 44100 162000 dpAudioNaudDefault = 4567 &&
        dpAudioMaud 44100 270000 dpAudioNaudDefault = 2740 &&
        dpAudioMaud 32000 270000 dpAudioNaudDefault = 1988 &&
        dpAudioMaud 96000 270000 dpAudioNaudDefault = 5965 &&
        dpAudioMaud 192000 540000 dpAudioNaudDefault = 5965 &&
        dpAudioMaud 0 270000 dpAudioNaudDefault = 0 &&
        dpAudioMaud 48000 0 dpAudioNaudDefault = 0 &&
        dpAudioMaud 48000 270000 0 = 0
    // Verify Maud satisfies DP 1.2/1.4 equation within +/- 0.5 LSB.
    let mutable maudErrOk = true
    for rate in [| 32000; 44100; 48000; 88200; 96000; 176400; 192000 |] do
        for link in [| 162000; 270000; 540000; 810000 |] do
            let m = dpAudioMaud rate link dpAudioNaudDefault
            let num = 512L * int64 rate * int64 dpAudioNaudDefault
            let den = int64 link * 1000L
            if m <= 0 || abs (int64 m * den - num) * 2L > den then maudErrOk <- false
    // Verify HDMI <-> DP transitions preserve upper control bits [31:22] and clear stale fields.
    let dpCfg = dpAudioCfgVal ((1 <<< 30) ||| (1 <<< 28) ||| (11 <<< 16) ||| (0x14 <<< 20) ||| (0x000 <<< 4))
    let dpCfgSw = dpAudioCfgValWithNaud (1 <<< 30) dpAudioNaudDefault
    let dpM = dpAudioMCtsVal ((0x3 <<< 22) ||| (1 <<< 20) ||| 0x12345)
    let dpMSw = dpAudioMCtsValWithMaud (0x3 <<< 22) 2983
    let hdmiM = hdmiAudioMCtsVal ((0x3 <<< 22) ||| (1 <<< 21) ||| (1 <<< 20) ||| 0x0042)
    let offDp = audioOffCfgVal dpCfgSw true
    let offHdmi = audioOffCfgVal ((1 <<< 28) ||| (11 <<< 16) ||| (0x14 <<< 20) ||| (0x000 <<< 4)) false
    let regEncOk =
        dpCfg = ((1 <<< 30) ||| (1 <<< 29)) &&
        dpCfgSw = ((1 <<< 30) ||| (1 <<< 29) ||| (1 <<< 28) ||| (0x08 <<< 20)) &&
        dpM = ((0x3 <<< 22) ||| (1 <<< 21)) &&
        dpMSw = ((0x3 <<< 22) ||| (1 <<< 21) ||| (1 <<< 20) ||| 2983) &&
        dpAudioMCtsValWithMaud (0x3 <<< 22) 0 = ((0x3 <<< 22) ||| (1 <<< 21)) &&
        hdmiM = ((0x3 <<< 22) ||| 0x0042) &&
        offDp = ((1 <<< 30) ||| (1 <<< 29) ||| (1 <<< 28)) &&
        offHdmi = ((1 <<< 28) ||| (11 <<< 16))
    // 5. Deep-color 30/36 bpp TMDS clocks fall back cleanly to auto N (0) in 24 bpp hdmiAudioN.
    let mutOk =
        let mutable ok = true
        for tmds in [| 185625; 222750; 370879; 371250; 445055; 445500 |] do
            for rate in [| 32000; 44100; 48000; 88200; 96000; 176400; 192000 |] do
                if hdmiAudioN rate tmds <> 0 then ok <- false
        ok && (hdmiAudioCfgVal (1 <<< 28) 297000 48000 371250 &&& (1 <<< 28)) = 0
    layoutOk && sptOk && wellOk && maudOk && maudErrOk && regEncOk && mutOk

// Wave 11: pwSkl PW_2 audio refcount/release hygiene, VBT Block 43 bounds &
// BDB >= 191 controller/polarity helpers, backlight controller normalization
// (SPT/KBP/CNP+ vs BXT/GLK/Gen11+), and DP audio link-rate / Maud/Naud helpers.
let checkGen9Wave11 () =
    // 1. HDA power refcounting (adGetPower / adPutPower / disconnect).
    let refOk =
        audioPowerRefNext 0 1 = 1 &&
        audioPowerRefNext 1 1 = 2 &&
        audioPowerRefNext 2 -1 = 1 &&
        audioPowerRefNext 1 -1 = 0 &&
        audioPowerRefNext 0 -1 = 0 &&       // spurious putPower clamps at 0
        audioPowerRefNext 3 0 = 0 &&        // disconnect resets to 0
        audioPowerRefNext 0 0 = 0
    // 2. pwSkl PW_2 release policy & HSW_PWR_WELL_CTL2 disable value (with -1 MMIO guard).
    let relOk =
        audioShouldReleaseWell 3 true 0 0 false &&
        not (audioShouldReleaseWell 3 false 0 0 false) && // did not own PW_2
        not (audioShouldReleaseWell 3 true 1 0 false) &&  // HDA still holds ref
        not (audioShouldReleaseWell 3 true 0 1 false) &&  // audio slot still active
        not (audioShouldReleaseWell 3 true 0 0 true) &&   // pipe B or C active
        not (audioShouldReleaseWell 1 true 0 0 false) &&  // non-pwSkl (pwTgl)
        not (audioShouldReleaseWell 2 true 0 0 false) &&  // non-pwSkl (pwXelpd)
        audioWellDisableVal -1 3 = -1 &&                  // unreadable MMIO
        audioWellDisableVal 0x00000001 3 = -1 &&          // PW_2 req bit (3) already clear
        audioWellDisableVal 0x0000000D 3 = 0x00000005 &&  // clears PW_2 req bit (3), keeps PW_1 & state
        audioWellDisableVal 0x00000031 1 = 0x00000011     // pwTgl: clears PW_3 req bit (5)
    // 3. Backlight controller normalization (SPT/KBP/CNP/CNL = 1 ctl; BXT/GLK/ICP+ = 2 ctls).
    let ctlOk =
        backlightControllerCount 0x1916 9 false = 1 &&    // SKL-U + SPT
        backlightControllerCount 0x5916 9 false = 1 &&    // KBL-U + SPT/KBP
        backlightControllerCount 0x3E9B 9 true = 1 &&     // CFL-H + CNP
        backlightControllerCount 0x9B41 9 true = 1 &&     // CML-U + CMP
        backlightControllerCount 0x5A50 10 false = 1 &&   // CNL
        backlightControllerCount 0x0A84 9 false = 2 &&    // BXT
        backlightControllerCount 0x3184 9 false = 2 &&    // GLK
        backlightControllerCount 0x8A52 11 false = 2 &&   // ICL
        backlightControllerCount 0x9A49 12 false = 2 &&   // TGL
        backlightControllerCount 0x46A6 13 false = 2 &&   // ADL-P
        normalizeBacklightController 0x5916 9 false 0 = 0 &&
        normalizeBacklightController 0x5916 9 false 1 = 0 &&
        normalizeBacklightController 0x5916 9 false 15 = 0 &&
        normalizeBacklightController 0x5916 9 false -1 = 0 &&
        normalizeBacklightController 0x3E9B 9 true 1 = 0 &&
        normalizeBacklightController 0x3184 9 false 1 = 1 &&
        normalizeBacklightController 0x3184 9 false 2 = 0 &&
        normalizeBacklightController 0x9A49 12 false 1 = 1 &&
        normalizeBacklightController 0x9A49 12 false 3 = 0
    // 4. Active-low polarity resolution & BLC_PWM_CTL encoding.
    let polOk =
        resolveBacklightActiveLow 2 1 0 = true &&
        resolveBacklightActiveLow 2 0 (1 <<< 29) = false &&
        resolveBacklightActiveLow -1 0 (1 <<< 29) = true &&   // no VBT: preserve HW active-low
        resolveBacklightActiveLow -1 0 0 = false &&           // no VBT: preserve HW active-high
        resolveBacklightActiveLow -1 1 -1 = false &&          // unreadable HW, no VBT
        backlightCtlVal true false = (1 <<< 29) &&
        backlightCtlVal true true = ((1 <<< 31) ||| (1 <<< 29)) &&
        backlightCtlVal false false = 0 &&
        backlightCtlVal false true = (1 <<< 31)
    // 5. VBT Block 43 bounds checking & BDB >= 191 control method decode.
    let struct (eType, eActLow, eHz) = vbtDecodeBlcEntry 0x06 200
    let struct (eTypeHi, eActLowHi, eHzHi) = vbtDecodeBlcEntry 0x02 0x12345
    let struct (mType, mCtl) = vbtDecodeBlcControl 0x12
    let vbtOk =
        vbtValidPanelType 0 &&
        vbtValidPanelType 15 &&
        not (vbtValidPanelType -1) &&
        not (vbtValidPanelType 16) &&
        not (vbtValidPanelType 255) &&
        vbtBlcEntryOffset 97 6 0 = 1 &&
        vbtBlcEntryOffset 97 6 15 = 91 &&
        vbtBlcEntryOffset 97 6 16 = -1 &&
        vbtBlcEntryOffset 96 6 15 = -1 &&                 // block too short for 16 entries
        vbtBlcEntryOffset 97 2 0 = -1 &&                  // entry_size < 3
        vbtBlcControlOffset 190 129 6 0 = -1 &&           // BDB < 191 has no backlight_control
        vbtBlcControlOffset 191 129 6 0 = 113 &&          // 1 + 96 + 16 + 0
        vbtBlcControlOffset 191 129 6 15 = 128 &&
        vbtBlcControlOffset 191 128 6 15 = -1 &&          // truncated control array
        eType = 2 && eActLow = 1 && eHz = 200 &&
        eTypeHi = 2 && eActLowHi = 0 && eHzHi = 0x2345 &&
        mType = 2 && mCtl = 1 && vbtDecodeBlcController 0x32 = 3
    // 6. DP link-rate validity & read-only/opt-in Maud/Naud register encoding.
    let dpLinkOk =
        isValidDpAudioLinkRate 162000 &&
        isValidDpAudioLinkRate 216000 &&
        isValidDpAudioLinkRate 243000 &&
        isValidDpAudioLinkRate 270000 &&
        isValidDpAudioLinkRate 324000 &&
        isValidDpAudioLinkRate 432000 &&
        isValidDpAudioLinkRate 540000 &&
        isValidDpAudioLinkRate 810000 &&
        not (isValidDpAudioLinkRate 0) &&
        not (isValidDpAudioLinkRate 148500) &&
        not (isValidDpAudioLinkRate 297000)
    let struct (hwCfg, hwM, hwMaud, hwNaud) = dpAudioRegVals (1 <<< 30) 0x12345 48000 270000 false
    let struct (swCfg, swM, swMaud, swNaud) = dpAudioRegVals (1 <<< 30) 0 48000 270000 true
    let struct (fbCfg, fbM, fbMaud, fbNaud) = dpAudioRegVals (1 <<< 30) 0x12345 0 270000 true
    let struct (fb2Cfg, fb2M, fb2Maud, fb2Naud) = dpAudioRegVals (1 <<< 30) 0x12345 48000 0 true
    let dpAudioOk =
        hwCfg = ((1 <<< 30) ||| (1 <<< 29)) &&
        hwM = (1 <<< 21) && hwMaud = 0 && hwNaud = 0 &&
        swNaud = dpAudioNaudDefault && swMaud = 2983 &&
        swCfg = dpAudioCfgValWithNaud (1 <<< 30) dpAudioNaudDefault &&
        swM = dpAudioMCtsValWithMaud 0 2983 &&
        fbCfg = hwCfg && fbM = hwM && fbMaud = 0 && fbNaud = 0 &&
        fb2Cfg = hwCfg && fb2M = hwM && fb2Maud = 0 && fb2Naud = 0
    refOk && relOk && ctlOk && polOk && vbtOk && dpLinkOk && dpAudioOk

// Wave 12: pipe B/C disable PW_2 release sequence, VBT Block 43 method->type
// (BDB >= 191) DDI PWM vs DSI DCS / VESA eDP AUX gating, and DP audio retrain
// link-rate update decision.
let checkGen9Wave12 () =
    // 1. Pipe B/C disable PW_2 release: pipe A audio acquired PW_2 (wellOwned = true);
    //    pipe A audio stopped while pipe B active (kept); pipe B disabled clears pipe B
    //    and releases PW_2 only when PowerRefs = 0, activeSlots = 0, pipesBCActive = false.
    let pipeBcSeqOk =
        not (audioShouldReleaseWell 3 true 0 0 true) &&   // before mdDisable clears pipe B/C
        audioShouldReleaseWell 3 true 0 0 false &&        // after mdDisable clears last pipe B/C
        not (audioShouldReleaseWell 3 true 1 0 false) &&  // HDA still holds power ref
        not (audioShouldReleaseWell 3 true 0 1 false) &&  // pipe A audio still active
        not (audioShouldReleaseWell 3 false 0 0 false) && // PW_2 was not owned by DisplayAudio
        not (audioShouldReleaseWell 1 true 0 0 false) &&  // pwTgl
        not (audioShouldReleaseWell 2 true 0 0 false) &&  // pwXelpd
        audioWellDisableVal 0x0000000D 3 = 0x00000005 &&  // clears PW_2 req bit (3)
        audioWellDisableVal 0x00000005 3 = -1             // already cleared
    // 2. VBT Block 43 method->type (BDB >= 191) DDI PWM vs eDP AUX / non-DDI gating.
    let blcMethodOk =
        vbtBlcMethodDisplayDdi = 2 &&
        vbtBlcMethodDsiDcs = 3 &&
        vbtBlcMethodVesaEdpAux = 5 &&
        vbtBlcUsesPchPwm -1 -1 &&                         // no VBT Block 43: legacy PWM fallback
        vbtBlcUsesPchPwm 2 -1 &&                          // BDB < 191: default DISPLAY_DDI
        vbtBlcUsesPchPwm 2 vbtBlcMethodDisplayDdi &&      // DISPLAY_DDI (2) -> PCH PWM
        not (vbtBlcUsesPchPwm 2 vbtBlcMethodPmic) &&      // PMIC (0) -> skip PCH PWM
        not (vbtBlcUsesPchPwm 2 vbtBlcMethodLpss) &&      // LPSS (1) -> skip PCH PWM
        not (vbtBlcUsesPchPwm 2 vbtBlcMethodDsiDcs) &&    // DSI DCS (3) -> skip PCH PWM
        not (vbtBlcUsesPchPwm 2 vbtBlcMethodPanelDriver) && // panel driver (4) -> skip PCH PWM
        not (vbtBlcUsesPchPwm 2 vbtBlcMethodVesaEdpAux) &&  // VESA eDP AUX (5) -> skip PCH PWM
        not (vbtBlcUsesPchPwm 2 15) &&                    // unknown method -> skip PCH PWM
        not (vbtBlcUsesPchPwm 0 vbtBlcMethodDisplayDdi) && // entry type NONE -> skip PCH PWM
        not (vbtBlcUsesPchPwm 1 vbtBlcMethodDisplayDdi) && // non-PWM entry -> skip PCH PWM
        vbtBlcIsAux 2 vbtBlcMethodVesaEdpAux &&
        not (vbtBlcIsAux 2 vbtBlcMethodDisplayDdi) &&
        not (vbtBlcIsAux 0 vbtBlcMethodVesaEdpAux)
    // 3. DP audio retrain link-rate change propagation + Maud/Naud recompute.
    let retrainOk =
        dpAudioNeedsLinkUpdate true true 540000 270000 &&
        dpAudioNeedsLinkUpdate true true 270000 162000 &&
        not (dpAudioNeedsLinkUpdate true true 270000 270000) && // unchanged
        not (dpAudioNeedsLinkUpdate true true 270000 0) &&      // invalid live rate
        not (dpAudioNeedsLinkUpdate false true 540000 270000) && // HDMI/DVI
        not (dpAudioNeedsLinkUpdate true false 540000 270000)    // inactive audio slot
    let struct (_, _, maud540, naud540) = dpAudioRegVals 0 0 48000 540000 true
    let struct (_, _, maud270, naud270) = dpAudioRegVals 0 0 48000 270000 true
    let struct (_, _, maud162, naud162) = dpAudioRegVals 0 0 48000 162000 true
    let maudShiftOk =
        naud540 = dpAudioNaudDefault && naud270 = dpAudioNaudDefault && naud162 = dpAudioNaudDefault &&
        maud540 = 1491 && maud270 = 2983 && maud162 = 4971 &&
        maud540 < maud270 && maud270 < maud162
    pipeBcSeqOk && blcMethodOk && retrainOk && maudShiftOk

// Wave 13:
//  1. eDP AUX/DPCD backlight helpers & callback-based AUX DPCD transactions
//     (0x701..0x704 caps, 0x720..0x723 control/mode/brightness 8-bit & 16-bit,
//     -1 / SEND_BUSY / timeout / NACK / DEFER retry / 0xFFFF payload safety).
//  2. Mock-MMIO mdDisable pwSkl PW_2 release sequencing:
//     pipe A audio -> pipe B on -> pipe A audio off -> pipe B off -> PW_2 release.
//  3. Mock-MMIO audio.WellOwned rollback on PW_2 release timeout + retries.
//  4. Mock-MMIO mdAudioSyncDpLink register assertions across in-place DP retrain
//     rate drop (540000 -> 270000 -> 162000 kHz), HW and opt-in SW Maud modes.
let checkGen9Wave13 () =
    // --- 1. eDP AUX/DPCD backlight encoding/decoding & mock AUX bank ---
    let struct (c16Ok, c16En, c16Lsb, c16Max) = edpAuxBlcDecodeCaps 0x05 0x06 0x00 0x00
    let struct (c8Ok, c8En, c8Lsb, c8Max) = edpAuxBlcDecodeCaps 0x01 0x02 0x00 0x00
    let struct (cNoAux, _, _, cNoMax) = edpAuxBlcDecodeCaps 0x05 0x01 0x00 0x00
    let struct (cErr, _, _, cErrMax) = edpAuxBlcDecodeCaps 0x05 0x06 -1 0x00
    let capsOk =
        c16Ok && c16En && c16Lsb && c16Max = 0xFFFF &&
        c8Ok && not c8En && not c8Lsb && c8Max = 0xFF &&
        not cNoAux && cNoMax = 0 &&
        not cErr && cErrMax = 0

    let mutable scaleOk =
        edpAuxBlcModeVal -1 true = -1 &&
        edpAuxBlcModeVal 0x10 true = 0x12 &&
        edpAuxBlcModeVal 0x12 false = 0x10 &&
        edpAuxBlcModeVal 0xFF true = 0xFE &&
        edpAuxBlcDisplayCtlVal -1 true = -1 &&
        edpAuxBlcDisplayCtlVal 0x10 true = 0x11 &&
        edpAuxBlcDisplayCtlVal 0x11 false = 0x10 &&
        edpAuxBlcEncodeBrightness 0x1234 true = struct (0x12, 0x34, 2) &&
        edpAuxBlcEncodeBrightness 0x12345 true = struct (0xFF, 0xFF, 2) &&
        edpAuxBlcEncodeBrightness -5 true = struct (0x00, 0x00, 2) &&
        edpAuxBlcEncodeBrightness 0xAB false = struct (0xAB, 0x00, 1) &&
        edpAuxBlcEncodeBrightness 0x123 false = struct (0xFF, 0x00, 1) &&
        edpAuxBlcDecodeBrightness 0x12 0x34 true = 0x1234 &&
        edpAuxBlcDecodeBrightness 0xFF 0xFF true = 0xFFFF &&
        edpAuxBlcDecodeBrightness 0xAB 0 false = 0xAB &&
        edpAuxBlcDecodeBrightness -1 0x34 true = -1 &&
        edpAuxBlcDecodeBrightness 0x12 -1 true = -1 &&
        edpAuxBlcPctFromLevel -1 true = -1
    for p = 0 to 100 do
        if edpAuxBlcPctFromLevel (edpAuxBlcLevelFromPct p false) false <> p then scaleOk <- false
        if edpAuxBlcPctFromLevel (edpAuxBlcLevelFromPct p true) true <> p then scaleOk <- false

    // Mock DP AUX controller bank with backing DPCD dictionary.
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0x06; dpcd.[0x703] <- 0x00; dpcd.[0x704] <- 0x00
    dpcd.[0x720] <- 0x10; dpcd.[0x721] <- 0x08; dpcd.[0x722] <- 0xFF; dpcd.[0x723] <- 0xFF
    let auxCtlReg = 0x64010
    let auxData0 = 0x64014
    let auxData1 = 0x64018
    let mutable auxCtlState = 0
    let mutable auxD0 = 0
    let mutable auxD1 = 0
    let mutable auxDeferLeft = 0
    let mutable auxForceCtl = 0 // 0 normal, -1 unreadable, 1 stuck busy, 2 timeout, 3 rxErr, 4 nack
    let mutable auxTxCount = 0
    let auxRead r =
        if r = auxCtlReg then
            if auxForceCtl = -1 then -1
            elif auxForceCtl = 1 then 1 <<< 31
            else auxCtlState
        elif r = auxData0 then auxD0
        elif r = auxData1 then auxD1
        else 0
    let auxWrite r v =
        if r = auxData0 then auxD0 <- v
        elif r = auxData1 then auxD1 <- v
        elif r = auxCtlReg then
            if (v &&& (1 <<< 31)) <> 0 then
                auxTxCount <- auxTxCount + 1
                let req = (auxD0 >>> 28) &&& 0xF
                let addr = (auxD0 >>> 8) &&& 0xFFFFF
                let len = (auxD0 &&& 0xFF) + 1
                if auxForceCtl = 2 then
                    auxCtlState <- 1 <<< 28
                elif auxForceCtl = 3 then
                    auxCtlState <- 1 <<< 25
                elif auxDeferLeft > 0 then
                    auxDeferLeft <- auxDeferLeft - 1
                    auxD0 <- 0x20 <<< 24 // native DEFER
                    auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                elif auxForceCtl = 4 then
                    auxD0 <- 0x10 <<< 24 // native NACK
                    auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                elif req = 9 then // native DPCD read
                    let getB a = if dpcd.ContainsKey a then dpcd.[a] else 0
                    let b0 = getB addr
                    let b1 = if len >= 2 then getB (addr + 1) else 0
                    let b2 = if len >= 3 then getB (addr + 2) else 0
                    let b3 = if len >= 4 then getB (addr + 3) else 0
                    auxD0 <- (b0 <<< 16) ||| (b1 <<< 8) ||| b2
                    auxD1 <- b3 <<< 24
                    auxCtlState <- (1 <<< 30) ||| ((len + 1) <<< 20)
                elif req = 8 then // native DPCD write
                    dpcd.[addr] <- (auxD1 >>> 24) &&& 0xFF
                    if len >= 2 then dpcd.[addr + 1] <- (auxD1 >>> 16) &&& 0xFF
                    auxD0 <- 0
                    auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                else
                    auxCtlState <- 1 <<< 25
            else
                auxCtlState <- auxCtlState &&& ~~~v
    let noDelay (_: int) = ()
    // Read 0x701..0x704 with 2 DEFER retries before ACK.
    auxDeferLeft <- 2
    let struct (rdCapOk, r701, r702, r703, r704) =
        edpAuxDpcdRead4 0 edpDpcdGeneralCap1 4 auxRead auxWrite noDelay
    let capTxCount = auxTxCount
    let struct (dSet, dEn, dLsb, dMax) = edpAuxBlcDecodeCaps r701 r702 r703 r704
    // Read 0x722..0x723 = 0xFFFF (must NOT be misread as MMIO -1 error).
    let struct (rdMaxOk, mHi, mLo, _, _) =
        edpAuxDpcdRead4 0 edpDpcdBacklightBrightnessMsb 2 auxRead auxWrite noDelay
    // Write mode (0x721), brightness (0x722..0x723 = 50% -> 32768 = 0x8000), enable (0x720).
    let wrModeOk =
        edpAuxDpcdWrite2 0 edpDpcdBacklightModeSet (edpAuxBlcModeVal dpcd.[0x721] true) 0 1 auxRead auxWrite noDelay
    let struct (bMsb, bLsb, bLen) = edpAuxBlcEncodeBrightness (edpAuxBlcLevelFromPct 50 true) true
    let wrBrtOk =
        edpAuxDpcdWrite2 0 edpDpcdBacklightBrightnessMsb bMsb bLsb bLen auxRead auxWrite noDelay
    let wrCtlOk =
        edpAuxDpcdWrite2 0 edpDpcdDisplayControl (edpAuxBlcDisplayCtlVal dpcd.[0x720] true) 0 1 auxRead auxWrite noDelay
    // Error guards: -1 CTL, stuck BUSY, timeout, rxErr, NACK.
    auxForceCtl <- -1
    let struct (errUnrd, _, _, _, _) = edpAuxDpcdRead4 0 edpDpcdGeneralCap1 4 auxRead auxWrite noDelay
    auxForceCtl <- 1
    let struct (errBusy, _, _, _, _) = edpAuxDpcdRead4 0 edpDpcdGeneralCap1 4 auxRead auxWrite noDelay
    auxForceCtl <- 2
    let errTout = edpAuxDpcdWrite2 0 edpDpcdDisplayControl 1 0 1 auxRead auxWrite noDelay
    auxForceCtl <- 3
    let errRx = edpAuxDpcdWrite2 0 edpDpcdDisplayControl 1 0 1 auxRead auxWrite noDelay
    auxForceCtl <- 4
    let errNack = edpAuxDpcdWrite2 0 edpDpcdDisplayControl 1 0 1 auxRead auxWrite noDelay
    auxForceCtl <- 0
    let auxBankOk =
        rdCapOk && dSet && dEn && dLsb && dMax = 0xFFFF && capTxCount = 3 &&
        rdMaxOk && edpAuxBlcDecodeBrightness mHi mLo true = 0xFFFF &&
        wrModeOk && dpcd.[0x721] = 0x0A &&
        wrBrtOk && dpcd.[0x722] = 0x80 && dpcd.[0x723] = 0x00 &&
        wrCtlOk && dpcd.[0x720] = 0x11 &&
        not errUnrd && not errBusy && not errTout && not errRx && not errNack

    // --- 2. Mock-MMIO mdDisable pwSkl PW_2 release sequencing ---
    let regPwrCtl = 0x45404
    let regAudCfg0 = 0x65000
    let regAudMCts0 = 0x65028
    let regAudVld = 0x650C0
    let regTransConfB = sklTransConfReg false 1 // 0x71008
    let regTransConfC = sklTransConfReg false 2 // 0x72008
    let mmio = System.Collections.Generic.Dictionary<int, int>()
    let mutable writes = 0
    let mutable wellOffStuck = false
    let mRd r = if mmio.ContainsKey r then mmio.[r] else 0
    let mWr r v =
        writes <- writes + 1
        if r = regPwrCtl then
            let cur = mRd r
            let req2 = 1 <<< 3
            let st2 = 1 <<< 2
            let next =
                if (v &&& req2) <> 0 then v ||| st2
                elif wellOffStuck then (v &&& ~~~req2) ||| (cur &&& st2)
                else v &&& ~~~st2
            mmio.[r] <- next
        elif r = regTransConfB || r = regTransConfC then
            mmio.[r] <- if (v &&& (1 <<< 31)) <> 0 then v ||| (1 <<< 30) else 0
        else
            mmio.[r] <- v
    let moPipe = [| 0; -1; -1 |]
    let aSlots = [| -1; -1; -1; -1 |]
    let aTmds = [| 0; 0; 0; 0 |]
    let aRates = [| 48000; 0; 0; 0 |]
    let mutable aPowerRefs = 0
    let mutable aWellOwned = false
    let aActiveSlots () =
        let mutable n = 0
        for t = 0 to 3 do if aSlots.[t] >= 0 then n <- n + 1
        n
    let pipesBcActive pwrCtl =
        let mutable active = false
        for s = 0 to moPipe.Length - 1 do
            if moPipe.[s] >= 1 then active <- true
        if not active && audioWellIsOn pwrCtl 3 then
            let cb = mRd regTransConfB
            let cc = mRd regTransConfC
            if cb = -1 || cc = -1 || (cb &&& 0xC0000000) <> 0 || (cc &&& 0xC0000000) <> 0 then
                active <- true
        active
    let mdWellOffModel idx =
        let cur = mRd regPwrCtl
        if cur = -1 then 0
        elif (cur &&& (1 <<< (2 * idx + 1))) = 0 then 1
        else
            mWr regPwrCtl (cur &&& ~~~(1 <<< (2 * idx + 1)))
            if ((mRd regPwrCtl) &&& (1 <<< (2 * idx))) = 0 then 1 else 0
    let adMaybeReleaseWell () =
        if audioShouldReleaseWell 3 aWellOwned aPowerRefs (aActiveSlots ()) false then
            let pwrCtl = mRd regPwrCtl
            if pwrCtl <> -1 && not (pipesBcActive pwrCtl) then
                let idx = audioPowerWellIdx 3
                if audioWellDisableVal pwrCtl 3 = -1 then
                    aWellOwned <- false
                elif mdWellOffModel idx = 1 then
                    aWellOwned <- false
    let mdAudioOff s =
        for t = 0 to 3 do
            if aSlots.[t] = s then
                if audioWellReady (mRd regPwrCtl) 3 then
                    let cfg = mRd (regAudCfg0 + t * 0x100)
                    if cfg <> -1 then mWr (regAudCfg0 + t * 0x100) (audioOffCfgVal cfg true)
                    let vld = mRd regAudVld
                    if vld <> -1 then mWr regAudVld (vld &&& ~~~(5 <<< (4 * t)))
                aSlots.[t] <- -1
                adMaybeReleaseWell ()
    let mdDisable s =
        let p = moPipe.[s]
        if p >= 0 then
            mdAudioOff s
            if p = 1 then mWr regTransConfB 0
            elif p = 2 then mWr regTransConfC 0
            moPipe.[s] <- -1
            if p >= 1 then adMaybeReleaseWell ()

    // Step A: initial PW_1 only (0x01); pipe A audio acquires PW_2 (0x0D, WellOwned = true).
    mmio.[regPwrCtl] <- 0x00000001
    mmio.[regAudCfg0] <- 1 <<< 29
    mmio.[regAudVld] <- 0x05
    mmio.[regTransConfB] <- 0
    mmio.[regTransConfC] <- 0
    mWr regPwrCtl 0x00000009 // becomes 0x0D
    aWellOwned <- true
    aSlots.[0] <- 0
    let seqStep1 = mRd regPwrCtl = 0x0000000D && aWellOwned && aActiveSlots () = 1

    // Step B: turn pipe B on.
    moPipe.[1] <- 1
    mWr regTransConfB 0x80000000 // becomes 0xC0000000
    let seqStep2 = mRd regTransConfB = 0xC0000000 && pipesBcActive (mRd regPwrCtl)

    // Step C: pipe A audio off while pipe B is still on -> PW_2 MUST stay on & owned.
    mdAudioOff 0
    let seqStep3 =
        aActiveSlots () = 0 &&
        mRd regAudCfg0 = audioOffCfgVal (1 <<< 29) true &&
        mRd regAudVld = 0 &&
        mRd regPwrCtl = 0x0000000D &&
        aWellOwned

    // Step D: pipe B off via mdDisable -> clears moPipe.[1] & TRANS_CONF_B, releases PW_2 (both req and state clear -> 0x01).
    mdDisable 1
    let seqStep4 =
        moPipe.[1] = -1 &&
        mRd regTransConfB = 0 &&
        mRd regPwrCtl = 0x00000001 &&
        not aWellOwned

    // Guard checks: HDA PowerRefs > 0, WellOwned = false, TRANS_CONF_C unreadable (-1).
    mmio.[regPwrCtl] <- 0x0000000D; aWellOwned <- true; aPowerRefs <- 1
    adMaybeReleaseWell ()
    let holdRefOk = mRd regPwrCtl = 0x0000000D && aWellOwned
    aPowerRefs <- 0; aWellOwned <- false
    adMaybeReleaseWell ()
    let holdUnownedOk = mRd regPwrCtl = 0x0000000D && not aWellOwned
    aWellOwned <- true; mmio.[regTransConfC] <- -1
    adMaybeReleaseWell ()
    let holdPipeCUnrdOk = mRd regPwrCtl = 0x0000000D && aWellOwned
    mmio.[regTransConfC] <- 0

    // --- 3. audio.WellOwned rollback on PW_2 release timeout ---
    mmio.[regPwrCtl] <- 0x0000000D
    aWellOwned <- true
    wellOffStuck <- true
    adMaybeReleaseWell ()
    // req bit 3 cleared to 0x05, state bit 2 stuck 1 -> mdWellOff timed out -> WellOwned MUST stay true.
    let timeoutStaysOwned = mRd regPwrCtl = 0x00000005 && aWellOwned
    // Unreadable PWR_WELL_CTL2 (-1) must leave WellOwned true with zero writes.
    mmio.[regPwrCtl] <- -1
    writes <- 0
    adMaybeReleaseWell ()
    let unrdStaysOwned = writes = 0 && aWellOwned
    // Req bit already clear (0x05) on retry clears WellOwned safely via audioWellDisableVal = -1.
    mmio.[regPwrCtl] <- 0x00000005
    adMaybeReleaseWell ()
    let clearAfterReqGone = not aWellOwned
    // Fresh release once hardware clears state bit 2 -> PW_2 off (0x01), WellOwned = false.
    mmio.[regPwrCtl] <- 0x0000000D
    aWellOwned <- true
    wellOffStuck <- false
    adMaybeReleaseWell ()
    let retryReleaseOk = mRd regPwrCtl = 0x00000001 && not aWellOwned
    let wellTimeoutOk = timeoutStaysOwned && unrdStaysOwned && clearAfterReqGone && retryReleaseOk

    // --- 4. mdAudioSyncDpLink register assertions across DP retrain rate drop ---
    let moRate = [| 540000 |]
    let syncDpLink (useSwMaud: bool) (s: int) (p: int) =
        if p >= 0 && p < 4 && aSlots.[p] = s then
            let oldRate = aTmds.[p]
            let newRate = moRate.[s]
            if dpAudioNeedsLinkUpdate true true oldRate newRate then
                if audioWellReady (mRd regPwrCtl) 3 then
                    aTmds.[p] <- newRate
                    let curCfg = mRd (regAudCfg0 + p * 0x100)
                    if curCfg <> -1 then
                        let curM = mRd (regAudMCts0 + p * 0x100)
                        let struct (cfgVal, mVal, _, _) =
                            dpAudioRegVals curCfg (if curM <> -1 then curM else 0) aRates.[p] newRate useSwMaud
                        mWr (regAudCfg0 + p * 0x100) cfgVal
                        if curM <> -1 then
                            mWr (regAudMCts0 + p * 0x100) mVal
                    if isValidDpAudioLinkRate newRate then 1 else 0
                else 0
            else 1
        else 1

    // HW Maud mode (default): 540000 -> 270000 -> 162000 kHz.
    mmio.[regPwrCtl] <- 0x00000005
    mmio.[regAudCfg0] <- (1 <<< 30) ||| (1 <<< 28) ||| (0x9 <<< 16) ||| (0x123 <<< 4)
    mmio.[regAudMCts0] <- (1 <<< 20) ||| 0x12345
    aSlots.[0] <- 0; aTmds.[0] <- 540000; aRates.[0] <- 48000; moRate.[0] <- 270000
    let hwR1 = syncDpLink false 0 0
    let hwOk1 =
        hwR1 = 1 && aTmds.[0] = 270000 &&
        mRd regAudCfg0 = ((1 <<< 30) ||| (1 <<< 29)) &&
        mRd regAudMCts0 = (1 <<< 21)
    // Unchanged rate: zero writes.
    writes <- 0
    let hwSame = syncDpLink false 0 0
    let hwSameOk = hwSame = 1 && writes = 0

    // Opt-in SW Maud mode: 540000 -> 270000 -> 162000 kHz exact Maud/Naud register encoding.
    aTmds.[0] <- 540000; moRate.[0] <- 540000
    mmio.[regAudCfg0] <- 1 <<< 30
    mmio.[regAudMCts0] <- 0
    // Force initial 540 MHz SW Maud via aTmds mismatch sentinel
    aTmds.[0] <- 810000
    let sw540 = syncDpLink true 0 0
    let sw540Ok =
        sw540 = 1 && aTmds.[0] = 540000 &&
        mRd regAudCfg0 = dpAudioCfgValWithNaud (1 <<< 30) dpAudioNaudDefault &&
        mRd regAudMCts0 = dpAudioMCtsValWithMaud 0 1491
    moRate.[0] <- 270000
    let sw270 = syncDpLink true 0 0
    let sw270Ok =
        sw270 = 1 && aTmds.[0] = 270000 &&
        mRd regAudCfg0 = dpAudioCfgValWithNaud (1 <<< 30) dpAudioNaudDefault &&
        mRd regAudMCts0 = dpAudioMCtsValWithMaud 0 2983
    moRate.[0] <- 162000
    let sw162 = syncDpLink true 0 0
    let sw162Ok =
        sw162 = 1 && aTmds.[0] = 162000 &&
        mRd regAudCfg0 = dpAudioCfgValWithNaud (1 <<< 30) dpAudioNaudDefault &&
        mRd regAudMCts0 = dpAudioMCtsValWithMaud 0 4971

    // PW_2 off: returns 0, zero writes, Tmds.[0] unchanged.
    mmio.[regPwrCtl] <- 0x00000001
    moRate.[0] <- 270000
    writes <- 0
    let pwOffRet = syncDpLink true 0 0
    let pwOffOk = pwOffRet = 0 && writes = 0 && aTmds.[0] = 162000

    // Invalid live rate (148500): returns 0.
    mmio.[regPwrCtl] <- 0x00000005
    moRate.[0] <- 148500
    let badRateOk = syncDpLink false 0 0 = 0

    // Unreadable AUD_CONFIG_A (-1): zero writes; unreadable AUD_M_CTS_ENABLE_A (-1): writes CFG only.
    mmio.[regAudCfg0] <- -1; mmio.[regAudMCts0] <- 0; aTmds.[0] <- 540000; moRate.[0] <- 270000
    writes <- 0
    let unrdCfgOk = syncDpLink true 0 0 = 1 && writes = 0
    mmio.[regAudCfg0] <- 1 <<< 30; mmio.[regAudMCts0] <- -1; aTmds.[0] <- 540000; moRate.[0] <- 270000
    writes <- 0
    let unrdMCtsOk =
        syncDpLink true 0 0 = 1 && writes = 1 &&
        mRd regAudCfg0 = dpAudioCfgValWithNaud (1 <<< 30) dpAudioNaudDefault &&
        mRd regAudMCts0 = -1

    let syncOk = hwOk1 && hwSameOk && sw540Ok && sw270Ok && sw162Ok && pwOffOk && badRateOk && unrdCfgOk && unrdMCtsOk
    capsOk && scaleOk && auxBankOk &&
    seqStep1 && seqStep2 && seqStep3 && seqStep4 && holdRefOk && holdUnownedOk && holdPipeCUnrdOk &&
    wellTimeoutOk && syncOk

// Wave 14:
//  1. edpAuxBlc PWM frequency AUX programming (0x724..0x726, 0x728, 0x72A..0x72F),
//     dynamic/vblank-synced update flags (0x702[7:6]), and hybrid PWM-pin + AUX-enable
//     detection with strict -1 / AUX-error guards.
//  2. Mock-MMIO adAcquireWell fuse-PG timeout rollback regression.
//  3. Mock-MMIO mdAudioOff PW_2 off logging regression.
let checkGen9Wave14 () =
    // --- 1. Extended DPCD flags, hybrid panel detection, mode/ctl helpers ---
    let struct (fAllFreq, fAllDyn, fAllVb, fAllHyb, fAllPwm, fAllEn) =
        edpAuxBlcDecodeFlags 0x05 0xE6
    let struct (fHybFreq, fHybDyn, fHybVb, fHybOnly, fHybPwm, fHybEn) =
        edpAuxBlcDecodeFlags 0x05 0x01
    let struct (fBothFreq, _, _, fBothHyb, _, _) =
        edpAuxBlcDecodeFlags 0x05 0x03
    let struct (fNoEnFreq, _, _, fNoEnHyb, fNoEnPwm, fNoEnAux) =
        edpAuxBlcDecodeFlags 0x01 0x01
    let struct (fNoTconFreq, _, _, fNoTconHyb, _, _) =
        edpAuxBlcDecodeFlags 0x04 0xE7
    let struct (fErr1, fErr2, fErr3, fErr4, fErr5, fErr6) =
        edpAuxBlcDecodeFlags -1 0xE7
    let struct (fErrB1, fErrB2, fErrB3, fErrB4, fErrB5, fErrB6) =
        edpAuxBlcDecodeFlags 0x05 -1
    let flagsOk =
        fAllFreq && fAllDyn && fAllVb && not fAllHyb && not fAllPwm && fAllEn &&
        not fHybFreq && not fHybDyn && not fHybVb && fHybOnly && fHybPwm && fHybEn &&
        edpAuxBlcIsHybrid 0x05 0x01 &&
        not fBothFreq && fBothHyb && edpAuxBlcIsHybrid 0x05 0x03 &&
        not fNoEnFreq && not fNoEnHyb && fNoEnPwm && not fNoEnAux &&
        not (edpAuxBlcIsHybrid 0x01 0x01) &&
        not fNoTconFreq && not fNoTconHyb &&
        not (fErr1 || fErr2 || fErr3 || fErr4 || fErr5 || fErr6) &&
        not (fErrB1 || fErrB2 || fErrB3 || fErrB4 || fErrB5 || fErrB6) &&
        not (edpAuxBlcIsHybrid -1 0x01) && not (edpAuxBlcIsHybrid 0x05 -1)

    let modeCtlExOk =
        edpAuxBlcFreqEnVal -1 true = -1 &&
        edpAuxBlcFreqEnVal 0x12 true = 0x1A &&
        edpAuxBlcFreqEnVal 0x1A false = 0x12 &&
        edpAuxBlcModeValEx -1 true true true = -1 &&
        edpAuxBlcModeValEx 0x40 true true false = 0x4A &&
        edpAuxBlcModeValEx 0x4A true true true = 0x5A &&
        edpAuxBlcModeValEx 0x5A false false false = 0x40 &&
        edpAuxBlcDisplayCtlValEx -1 true true = -1 &&
        edpAuxBlcDisplayCtlValEx 0x10 true true = 0x91 &&
        edpAuxBlcDisplayCtlValEx 0x91 true false = 0x11 &&
        edpAuxBlcDisplayCtlValEx 0x91 false false = 0x10

    // --- 2. PWM frequency capability & pre-divider math ---
    let freqCapOk =
        edpAuxBlcDecodeFreqCap 0x01 0x02 0x03 = 0x010203 &&
        edpAuxBlcDecodeFreqCap 0xFF 0xFF 0xFF = 0xFFFFFF &&
        edpAuxBlcDecodeFreqCap -1 0x02 0x03 = -1 &&
        edpAuxBlcDecodeFreqCap 0x01 -1 0x03 = -1 &&
        edpAuxBlcDecodeFreqCap 0x01 0x02 -1 = -1 &&
        edpAuxBlcDecodePwmgenRange 0xE8 0xF0 = struct (true, 8, 16) &&
        edpAuxBlcDecodePwmgenRange 0x0C 0x08 = struct (false, 0, 0) &&
        edpAuxBlcDecodePwmgenRange 0x08 0x11 = struct (false, 0, 0) &&
        edpAuxBlcDecodePwmgenRange -1 0x10 = struct (false, 0, 0) &&
        edpAuxBlcDecodePwmgenRange 0x08 -1 = struct (false, 0, 0) &&
        edpAuxBlcEncodeFreqSet 0 = -1 &&
        edpAuxBlcEncodeFreqSet -1 = -1 &&
        edpAuxBlcEncodeFreqSet 1 = 1 &&
        edpAuxBlcEncodeFreqSet 255 = 255 &&
        edpAuxBlcEncodeFreqSet 256 = -1 &&
        edpAuxBlcDecodeFreqSet -1 = -1 &&
        edpAuxBlcDecodeFreqSet 0 = 0 &&
        edpAuxBlcDecodeFreqSet 0x123 = 0x23

    let struct (fit200, pn200, f200) = edpAuxBlcCalcFreqPreDivider 200 8 16 0 0
    let hz200 = edpAuxBlcFreqHzFromPreDivider f200 pn200
    let struct (fit1k, pn1k, f1k) = edpAuxBlcCalcFreqPreDivider 1000 8 16 0 0
    let hz1k = edpAuxBlcFreqHzFromPreDivider f1k pn1k
    // Constrained capMinFxp/capMaxFxp forces selecting a lower pn to hit [135000, 140000].
    let struct (fitCap, pnCap, fCap) = edpAuxBlcCalcFreqPreDivider 200 8 16 135000 140000
    let capFxp = fCap * (1 <<< pnCap)
    let struct (fitBad1, _, _) = edpAuxBlcCalcFreqPreDivider 50000000 8 16 0 0
    let struct (fitBad2, _, _) = edpAuxBlcCalcFreqPreDivider 0 8 16 0 0
    let struct (fitBad3, _, _) = edpAuxBlcCalcFreqPreDivider 200 12 8 0 0
    let struct (fitBad4, _, _) = edpAuxBlcCalcFreqPreDivider 200 8 16 -1 0
    let struct (fitBad5, _, _) = edpAuxBlcCalcFreqPreDivider 200 8 16 200000 100000
    let freqMathOk =
        fit200 && pn200 = 16 && f200 = 2 && hz200 = 206 &&
        fit1k && pn1k = 15 && f1k = 1 && hz1k = 824 &&
        fitCap && pnCap < 16 && capFxp >= 135000 && capFxp <= 140000 &&
        not fitBad1 && not fitBad2 && not fitBad3 && not fitBad4 && not fitBad5 &&
        edpAuxBlcFreqHzFromPreDivider 0 16 = 0 &&
        edpAuxBlcFreqHzFromPreDivider 2 17 = 0

    // --- 3. Mock DP AUX bank: 3-byte freq cap read (0x72A..0x72F), 0x724/0x728/0x721 write & error guards ---
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0xE6; dpcd.[0x703] <- 0x00; dpcd.[0x704] <- 0x00
    dpcd.[0x720] <- 0x00; dpcd.[0x721] <- 0x02
    dpcd.[0x725] <- 0x08; dpcd.[0x726] <- 0x10
    // capMin = 0x000100 (256), capMax = 0x040000 (262144)
    dpcd.[0x72A] <- 0x00; dpcd.[0x72B] <- 0x01; dpcd.[0x72C] <- 0x00
    dpcd.[0x72D] <- 0x04; dpcd.[0x72E] <- 0x00; dpcd.[0x72F] <- 0x00
    let auxCtlReg = 0x64010
    let auxData0 = 0x64014
    let auxData1 = 0x64018
    let mutable auxCtlState = 0
    let mutable auxD0 = 0
    let mutable auxD1 = 0
    let mutable auxForce = 0 // 0 ok, -1 unrd, 1 busy, 2 timeout, 4 nack
    let auxRead r =
        if r = auxCtlReg then
            if auxForce = -1 then -1
            elif auxForce = 1 then 1 <<< 31
            else auxCtlState
        elif r = auxData0 then auxD0
        elif r = auxData1 then auxD1
        else 0
    let auxWrite r v =
        if r = auxData0 then auxD0 <- v
        elif r = auxData1 then auxD1 <- v
        elif r = auxCtlReg then
            if (v &&& (1 <<< 31)) <> 0 then
                let req = (auxD0 >>> 28) &&& 0xF
                let addr = (auxD0 >>> 8) &&& 0xFFFFF
                let len = (auxD0 &&& 0xFF) + 1
                if auxForce = 2 then auxCtlState <- 1 <<< 28
                elif auxForce = 4 then
                    auxD0 <- 0x10 <<< 24
                    auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                elif req = 9 then
                    let getB a = if dpcd.ContainsKey a then dpcd.[a] else 0
                    let b0 = getB addr
                    let b1 = if len >= 2 then getB (addr + 1) else 0
                    let b2 = if len >= 3 then getB (addr + 2) else 0
                    let b3 = if len >= 4 then getB (addr + 3) else 0
                    auxD0 <- (b0 <<< 16) ||| (b1 <<< 8) ||| b2
                    auxD1 <- b3 <<< 24
                    auxCtlState <- (1 <<< 30) ||| ((len + 1) <<< 20)
                elif req = 8 then
                    dpcd.[addr] <- (auxD1 >>> 24) &&& 0xFF
                    if len >= 2 then dpcd.[addr + 1] <- (auxD1 >>> 16) &&& 0xFF
                    auxD0 <- 0
                    auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                else auxCtlState <- 1 <<< 25
            else auxCtlState <- auxCtlState &&& ~~~v
    let noDelay (_: int) = ()
    let struct (okCaps, rc1, rc2, _, _) = edpAuxDpcdRead4 0 edpDpcdGeneralCap1 2 auxRead auxWrite noDelay
    let struct (rFreqCap, rDynCap, rVbCap, _, _, _) = edpAuxBlcDecodeFlags rc1 rc2
    let struct (okPn, rpMin, rpMax, _, _) = edpAuxDpcdRead4 0 edpDpcdPwmgenBitCountCapMin 2 auxRead auxWrite noDelay
    let struct (pnOk, dPnMin, dPnMax) = edpAuxBlcDecodePwmgenRange rpMin rpMax
    let struct (okMin, mn0, mn1, mn2, _) = edpAuxDpcdRead4 0 edpDpcdBacklightFreqCapMinMsb 3 auxRead auxWrite noDelay
    let struct (okMax, mx0, mx1, mx2, _) = edpAuxDpcdRead4 0 edpDpcdBacklightFreqCapMaxMsb 3 auxRead auxWrite noDelay
    let dCapMin = edpAuxBlcDecodeFreqCap mn0 mn1 mn2
    let dCapMax = edpAuxBlcDecodeFreqCap mx0 mx1 mx2
    let struct (dFit, dPn, dF) = edpAuxBlcCalcFreqPreDivider 200 dPnMin dPnMax dCapMin dCapMax
    let wrPnOk = edpAuxDpcdWrite2 0 edpDpcdPwmgenBitCount (dPn &&& edpPwmgenBitCountMask) 0 1 auxRead auxWrite noDelay
    let wrFreqOk = edpAuxDpcdWrite2 0 edpDpcdBacklightFreqSet (edpAuxBlcEncodeFreqSet dF) 0 1 auxRead auxWrite noDelay
    let struct (okM, rm, _, _, _) = edpAuxDpcdRead4 0 edpDpcdBacklightModeSet 1 auxRead auxWrite noDelay
    let wrModeOk = edpAuxDpcdWrite2 0 edpDpcdBacklightModeSet (edpAuxBlcFreqEnVal rm true) 0 1 auxRead auxWrite noDelay
    let struct (okC, rc, _, _, _) = edpAuxDpcdRead4 0 edpDpcdDisplayControl 1 auxRead auxWrite noDelay
    let wrCtlOk = edpAuxDpcdWrite2 0 edpDpcdDisplayControl (edpAuxBlcDisplayCtlValEx rc true rVbCap) 0 1 auxRead auxWrite noDelay
    // Error guards must fail cleanly and leave dpcd[0x728] untouched.
    auxForce <- -1
    let eUnrd = edpAuxDpcdWrite2 0 edpDpcdBacklightFreqSet 99 0 1 auxRead auxWrite noDelay
    auxForce <- 1
    let eBusy = edpAuxDpcdWrite2 0 edpDpcdBacklightFreqSet 99 0 1 auxRead auxWrite noDelay
    auxForce <- 2
    let eTout = edpAuxDpcdWrite2 0 edpDpcdBacklightFreqSet 99 0 1 auxRead auxWrite noDelay
    auxForce <- 4
    let eNack = edpAuxDpcdWrite2 0 edpDpcdBacklightFreqSet 99 0 1 auxRead auxWrite noDelay
    auxForce <- 0
    let auxFreqOk =
        okCaps && rFreqCap && rDynCap && rVbCap &&
        okPn && pnOk && dPnMin = 8 && dPnMax = 16 &&
        okMin && dCapMin = 256 && okMax && dCapMax = 262144 &&
        dFit && dPn = 16 && dF = 2 &&
        wrPnOk && dpcd.[0x724] = 16 &&
        wrFreqOk && dpcd.[0x728] = 2 &&
        okM && wrModeOk && dpcd.[0x721] = 0x0A &&
        okC && wrCtlOk && dpcd.[0x720] = 0x81 &&
        not eUnrd && not eBusy && not eTout && not eNack

    // --- 4. Mock-MMIO adAcquireWell fuse-PG timeout rollback regression ---
    let regPwrCtl = 0x45404
    let regAudCfg0 = 0x65000
    let regAudVld = 0x650C0
    let regTransConfB = sklTransConfReg false 1
    let regTransConfC = sklTransConfReg false 2
    let mmio = System.Collections.Generic.Dictionary<int, int>()
    let logs = System.Collections.Generic.List<string>()
    let mutable writes = 0
    let mutable audWrites = 0
    let mutable notifyCount = 0
    let mutable fusePgResult = 1
    let mutable wellOffStuck = false
    let mRd r = if mmio.ContainsKey r then mmio.[r] else 0
    let mWr r v =
        writes <- writes + 1
        if r = regAudCfg0 || r = regAudVld then audWrites <- audWrites + 1
        if r = regPwrCtl then
            let cur = mRd r
            let req2 = 1 <<< 3
            let st2 = 1 <<< 2
            let next =
                if (v &&& req2) <> 0 then v ||| st2
                elif wellOffStuck then (v &&& ~~~req2) ||| (cur &&& st2)
                else v &&& ~~~st2
            mmio.[r] <- next
        else
            mmio.[r] <- v
    let moPipe = [| 0; -1; -1 |]
    let aSlots = [| -1; -1; -1; -1 |]
    let aEldLen = [| 0; 0; 0; 0 |]
    let mutable aPowerRefs = 0
    let mutable aWellOwned = false
    let aActiveSlots () =
        let mutable n = 0
        for t = 0 to 3 do if aSlots.[t] >= 0 then n <- n + 1
        n
    let pipesBcActive pwrCtl =
        let mutable active = false
        for s = 0 to moPipe.Length - 1 do
            if moPipe.[s] >= 1 then active <- true
        if not active && audioWellIsOn pwrCtl 3 then
            let cb = mRd regTransConfB
            let cc = mRd regTransConfC
            if cb = -1 || cc = -1 || (cb &&& 0xC0000000) <> 0 || (cc &&& 0xC0000000) <> 0 then
                active <- true
        active
    let mdWellOn idx =
        let cur = mRd regPwrCtl
        if cur = -1 then 0
        else
            mWr regPwrCtl (cur ||| (1 <<< (2 * idx + 1)))
            if ((mRd regPwrCtl) &&& (1 <<< (2 * idx))) <> 0 then 1 else 0
    let mdWellOff idx =
        let cur = mRd regPwrCtl
        if cur = -1 then 0
        elif (cur &&& (1 <<< (2 * idx + 1))) = 0 then 1
        else
            mWr regPwrCtl (cur &&& ~~~(1 <<< (2 * idx + 1)))
            if ((mRd regPwrCtl) &&& (1 <<< (2 * idx))) = 0 then 1 else 0
    let adAcquireWell idx =
        let wells = 3 // pwSkl
        let pwrBefore = mRd regPwrCtl
        if pwrBefore = -1 then 0
        else
            let reqBit = 1 <<< (2 * idx + 1)
            let stateBit = 1 <<< (2 * idx)
            let wasRequested = (pwrBefore &&& reqBit) <> 0
            let wasOn = (pwrBefore &&& stateBit) <> 0
            let ok = mdWellOn idx
            let f = if ok = 1 then fusePgResult else 0
            if ok = 1 && f = 1 then
                if wells = 3 && not wasRequested && not wasOn then
                    aWellOwned <- true
                1
            else
                if audioShouldReleaseWell wells (not wasRequested && not wasOn) aPowerRefs (aActiveSlots ()) false then
                    let pwrNow = mRd regPwrCtl
                    if pwrNow <> -1 && (pwrNow &&& reqBit) <> 0 && not (pipesBcActive pwrNow) then
                        let _ = mdWellOff idx
                        ()
                0
    let adMaybeReleaseWell () =
        if audioShouldReleaseWell 3 aWellOwned aPowerRefs (aActiveSlots ()) false then
            let pwrCtl = mRd regPwrCtl
            if pwrCtl <> -1 && not (pipesBcActive pwrCtl) then
                let idx = audioPowerWellIdx 3
                if audioWellDisableVal pwrCtl 3 = -1 then
                    aWellOwned <- false
                elif mdWellOff idx = 1 then
                    aWellOwned <- false
                else
                    logs.Add "[AUDIO] PW_2 release timeout\n"
    let mdAudioOff s =
        for t = 0 to 3 do
            if aSlots.[t] = s then
                if audioWellReady (mRd regPwrCtl) 3 then
                    let cfg = mRd (regAudCfg0 + t * 0x100)
                    if cfg <> -1 then mWr (regAudCfg0 + t * 0x100) (audioOffCfgVal cfg true)
                    let vld = mRd regAudVld
                    if vld <> -1 then mWr regAudVld (vld &&& ~~~(5 <<< (4 * t)))
                else
                    logs.Add "[AUDIO] power well off, skipping AUD_* disable writes\n"
                aSlots.[t] <- -1
                aEldLen.[t] <- 0
                adMaybeReleaseWell ()
                logs.Add "[AUDIO] audio off\n"
                notifyCount <- notifyCount + 1

    // Case A: pwrBefore = -1 -> returns 0, zero writes.
    mmio.[regPwrCtl] <- -1; mmio.[regTransConfB] <- 0; mmio.[regTransConfC] <- 0
    aPowerRefs <- 0; aWellOwned <- false; writes <- 0; fusePgResult <- 0
    let acqUnrdOk = adAcquireWell 1 = 0 && writes = 0 && not aWellOwned

    // Case B: PW_2 off -> on -> fuse-PG timeout with pipe B/C off -> rolls back to 0x01, WellOwned false.
    mmio.[regPwrCtl] <- 0x00000001; aWellOwned <- false; fusePgResult <- 0; writes <- 0
    let acqRollbackOk =
        adAcquireWell 1 = 0 && mRd regPwrCtl = 0x00000001 && not aWellOwned && writes = 2

    // Case C: fuse-PG timeout while pipe B became active -> MUST NOT turn off PW_2.
    mmio.[regPwrCtl] <- 0x00000001; mmio.[regTransConfB] <- 0xC0000000
    aWellOwned <- false; fusePgResult <- 0; writes <- 0
    let acqHoldPipeBOk =
        adAcquireWell 1 = 0 && mRd regPwrCtl = 0x0000000D && not aWellOwned && writes = 1
    mmio.[regTransConfB] <- 0

    // Case D: fuse-PG timeout while PowerRefs > 0 -> MUST NOT turn off PW_2.
    mmio.[regPwrCtl] <- 0x00000001; aPowerRefs <- 1; aWellOwned <- false; fusePgResult <- 0
    let acqHoldRefOk = adAcquireWell 1 = 0 && mRd regPwrCtl = 0x0000000D && not aWellOwned
    aPowerRefs <- 0

    // Case E: PW_2 already on (not acquired by us) -> fuse-PG timeout MUST NOT turn it off.
    mmio.[regPwrCtl] <- 0x0000000D; aWellOwned <- false; fusePgResult <- 0
    let acqHoldPreOnOk = adAcquireWell 1 = 0 && mRd regPwrCtl = 0x0000000D && not aWellOwned

    // Case F: PW_2 off -> on -> fuse-PG succeeds -> WellOwned true, returns 1.
    mmio.[regPwrCtl] <- 0x00000001; aWellOwned <- false; fusePgResult <- 1
    let acqSuccessOwnOk = adAcquireWell 1 = 1 && mRd regPwrCtl = 0x0000000D && aWellOwned

    // Case G: PW_2 already on -> fuse-PG succeeds -> WellOwned stays false, returns 1.
    mmio.[regPwrCtl] <- 0x0000000D; aWellOwned <- false; fusePgResult <- 1
    let acqSuccessPreOnOk = adAcquireWell 1 = 1 && mRd regPwrCtl = 0x0000000D && not aWellOwned

    let acqOk =
        acqUnrdOk && acqRollbackOk && acqHoldPipeBOk && acqHoldRefOk &&
        acqHoldPreOnOk && acqSuccessOwnOk && acqSuccessPreOnOk

    // --- 5. Mock-MMIO mdAudioOff PW_2 off logging regression ---
    let skipMsg = "[AUDIO] power well off, skipping AUD_* disable writes\n"
    let hasLog msg = logs.Contains msg

    // Subcase 5a: PW_2 off (0x01) -> logs skip message, zero AUD_* writes, clears slot/ELD, notifies.
    logs.Clear(); audWrites <- 0; notifyCount <- 0
    mmio.[regPwrCtl] <- 0x00000001
    mmio.[regAudCfg0] <- 1 <<< 29; mmio.[regAudVld] <- 0x05
    aSlots.[0] <- 0; aEldLen.[0] <- 48; aWellOwned <- false
    mdAudioOff 0
    let offPwOffOk =
        hasLog skipMsg && hasLog "[AUDIO] audio off\n" &&
        audWrites = 0 && aSlots.[0] = -1 && aEldLen.[0] = 0 && notifyCount = 1

    // Subcase 5b: PWR_WELL_CTL2 unreadable (-1) -> logs skip message, zero AUD_* writes, keeps WellOwned true.
    logs.Clear(); audWrites <- 0; notifyCount <- 0
    mmio.[regPwrCtl] <- -1
    aSlots.[0] <- 0; aEldLen.[0] <- 32; aWellOwned <- true
    mdAudioOff 0
    let offUnrdOk =
        hasLog skipMsg && hasLog "[AUDIO] audio off\n" &&
        audWrites = 0 && aSlots.[0] = -1 && aEldLen.[0] = 0 && aWellOwned && notifyCount = 1

    // Subcase 5c: PW_2 on (0x0D) -> NO skip message, writes AUD_*, releases PW_2 to 0x01.
    logs.Clear(); audWrites <- 0; notifyCount <- 0
    mmio.[regPwrCtl] <- 0x0000000D
    mmio.[regAudCfg0] <- 1 <<< 29; mmio.[regAudVld] <- 0x05
    aSlots.[0] <- 0; aEldLen.[0] <- 48; aWellOwned <- true
    mdAudioOff 0
    let offPwOnOk =
        not (hasLog skipMsg) && hasLog "[AUDIO] audio off\n" &&
        audWrites = 2 && mRd regPwrCtl = 0x00000001 && not aWellOwned &&
        aSlots.[0] = -1 && aEldLen.[0] = 0 && notifyCount = 1

    let mdOffLogOk = offPwOffOk && offUnrdOk && offPwOnOk
    flagsOk && modeCtlExOk && freqCapOk && freqMathOk && auxFreqOk && acqOk && mdOffLogOk

let checkGen9Wave15 () =
    // --- 1. Pure helpers: dynamic backlight cap gating & PWMGEN readback verify ---
    let pureOk =
        edpAuxBlcDynamicVal 0x0A true true = 0x1A &&
        edpAuxBlcDynamicVal 0x1A true false = 0x0A &&
        edpAuxBlcDynamicVal 0x0A false true = -1 &&
        edpAuxBlcDynamicVal 0x1A false false = 0x0A &&
        edpAuxBlcDynamicVal -1 true true = -1 &&
        edpAuxBlcDynamicVal -1 false false = -1 &&
        edpAuxBlcDynamicVal 0xE2 true true = 0xF2 &&
        edpAuxBlcPwmgenMatches 0x10 16 &&
        edpAuxBlcPwmgenMatches 0xF0 16 &&
        not (edpAuxBlcPwmgenMatches 0x0F 16) &&
        not (edpAuxBlcPwmgenMatches -1 16) &&
        not (edpAuxBlcPwmgenMatches 0x10 -1) &&
        not (edpAuxBlcPwmgenMatches 0x10 17)

    // --- 2. Mock-DPCD harness mirroring drivers/graphics/intel/intel_dp.fs & intelPanelPowerOff ---
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    let mutable auxForce = 0          // 0 ok, -1 unrd, 1 busy, 2 timeout, 4 nack
    let mutable failReadAddr = -1
    let mutable failWriteAddr = -1
    let mutable failWriteCount = 0    // 0 = always fail when addr matches, N = fail on Nth write
    let mutable failNthReadAddr = -1
    let mutable failNthReadSkip = 0   // skip this many reads before failing
    let mutable clamp724Val = -1      // >= 0 forces 0x724 to store this clamped value on write
    let mutable clamp724Once = false  // true = clamp only the next write to 0x724
    let mutable auxReadCount = 0
    let mutable auxWriteCount = 0
    let mutable write720Count = 0
    let mutable write721Count = 0
    let mutable write724Count = 0
    let mutable write728Count = 0
    let readHits = System.Collections.Generic.Dictionary<int, int>()
    let writeHits = System.Collections.Generic.Dictionary<int, int>()
    let bump (d: System.Collections.Generic.Dictionary<int, int>) k =
        let prev = if d.ContainsKey k then d.[k] else 0
        d.[k] <- prev + 1
        prev + 1
    let auxCtlReg = 0x64010
    let auxData0 = 0x64014
    let auxData1 = 0x64018
    let mutable auxCtlState = 0
    let mutable auxD0 = 0
    let mutable auxD1 = 0
    let auxRead r =
        if r = auxCtlReg then
            if auxForce = -1 then -1
            elif auxForce = 1 then 1 <<< 31
            else auxCtlState
        elif r = auxData0 then auxD0
        elif r = auxData1 then auxD1
        else 0
    let auxWrite r v =
        if r = auxData0 then auxD0 <- v
        elif r = auxData1 then auxD1 <- v
        elif r = auxCtlReg then
            if (v &&& (1 <<< 31)) <> 0 then
                let req = (auxD0 >>> 28) &&& 0xF
                let addr = (auxD0 >>> 8) &&& 0xFFFFF
                let len = (auxD0 &&& 0xFF) + 1
                if auxForce = 2 then auxCtlState <- 1 <<< 28
                elif auxForce = 4 then
                    auxD0 <- 0x10 <<< 24
                    auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                elif req = 9 then
                    auxReadCount <- auxReadCount + 1
                    let hit = bump readHits addr
                    let nackRead =
                        addr = failReadAddr ||
                        (addr = failNthReadAddr && hit > failNthReadSkip)
                    if nackRead then
                        auxD0 <- 0x10 <<< 24
                        auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                    else
                        let getB a = if dpcd.ContainsKey a then dpcd.[a] else 0
                        let b0 = getB addr
                        let b1 = if len >= 2 then getB (addr + 1) else 0
                        let b2 = if len >= 3 then getB (addr + 2) else 0
                        let b3 = if len >= 4 then getB (addr + 3) else 0
                        auxD0 <- (b0 <<< 16) ||| (b1 <<< 8) ||| b2
                        auxD1 <- b3 <<< 24
                        auxCtlState <- (1 <<< 30) ||| ((len + 1) <<< 20)
                elif req = 8 then
                    auxWriteCount <- auxWriteCount + 1
                    let hit = bump writeHits addr
                    let nackWrite =
                        addr = failWriteAddr && (failWriteCount = 0 || hit = failWriteCount)
                    if nackWrite then
                        auxD0 <- 0x10 <<< 24
                        auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                    else
                        let b0 = (auxD1 >>> 24) &&& 0xFF
                        let stored =
                            if addr = edpDpcdPwmgenBitCount && clamp724Val >= 0 then
                                let v = clamp724Val
                                if clamp724Once then clamp724Val <- -1; clamp724Once <- false
                                v
                            else b0
                        dpcd.[addr] <- stored
                        if len >= 2 then dpcd.[addr + 1] <- (auxD1 >>> 16) &&& 0xFF
                        if addr = edpDpcdDisplayControl then write720Count <- write720Count + 1
                        elif addr = edpDpcdBacklightModeSet then write721Count <- write721Count + 1
                        elif addr = edpDpcdPwmgenBitCount then write724Count <- write724Count + 1
                        elif addr = edpDpcdBacklightFreqSet then write728Count <- write728Count + 1
                        auxD0 <- 0
                        auxCtlState <- (1 <<< 30) ||| (1 <<< 20)
                else auxCtlState <- 1 <<< 25
            else auxCtlState <- auxCtlState &&& ~~~v
    let noDelay (_: int) = ()
    let dpcdReadN addr len =
        let struct (ok, b0, b1, b2, b3) = edpAuxDpcdRead4 0 addr len auxRead auxWrite noDelay
        if ok then struct (len, b0, b1, b2, b3) else struct (0, 0, 0, 0, 0)
    let dpcdRead1 addr =
        let struct (n, b0, _, _, _) = dpcdReadN addr 1
        if n >= 1 then b0 else -1
    let dpcdWrite1 addr v =
        if edpAuxDpcdWrite2 0 addr v 0 1 auxRead auxWrite noDelay then 1 else 0
    let resetCounters () =
        auxForce <- 0; failReadAddr <- -1; failWriteAddr <- -1; failWriteCount <- 0
        failNthReadAddr <- -1; failNthReadSkip <- 0; clamp724Val <- -1; clamp724Once <- false
        auxReadCount <- 0; auxWriteCount <- 0
        write720Count <- 0; write721Count <- 0; write724Count <- 0; write728Count <- 0
        readHits.Clear(); writeHits.Clear()
    let resetDpcd () =
        dpcd.Clear()
        dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0xE6; dpcd.[0x703] <- 0x00; dpcd.[0x704] <- 0x00
        dpcd.[0x720] <- 0x00; dpcd.[0x721] <- 0x00
        dpcd.[0x722] <- 0x00; dpcd.[0x723] <- 0x00
        dpcd.[0x724] <- 0x0C; dpcd.[0x725] <- 0x08; dpcd.[0x726] <- 0x10
        dpcd.[0x728] <- 0x05
        dpcd.[0x72A] <- 0x00; dpcd.[0x72B] <- 0x01; dpcd.[0x72C] <- 0x00
        dpcd.[0x72D] <- 0x04; dpcd.[0x72E] <- 0x00; dpcd.[0x72F] <- 0x00

    let mutable blcReady = 0
    let mutable blcLsb = 0
    let mutable blcEn = 0
    let mutable blcMax = 0
    let mutable blcFreqAuxCap = 0
    let mutable blcDynCap = 0
    let mutable blcVblankCap = 0
    let mutable blcHybrid = 0
    let mutable blcFreqSet = 0
    let mutable blcPwmPn = 0
    let mutable vbtHz = 0
    let mutable ppCtlReg = 0x00000007

    let mdEdpAuxBlcProbe () =
        blcReady <- 0; blcLsb <- 0; blcEn <- 0; blcMax <- 0
        blcFreqAuxCap <- 0; blcDynCap <- 0; blcVblankCap <- 0
        blcHybrid <- 0; blcFreqSet <- 0; blcPwmPn <- 0
        let struct (n, c1, c2, c3, c4) = dpcdReadN edpDpcdGeneralCap1 4
        if n < 4 then 0
        else
            let struct (auxSet, auxEn, lsb, maxLvl) = edpAuxBlcDecodeCaps c1 c2 c3 c4
            let struct (freqCap, dynCap, vbCap, hybrid, _, _) = edpAuxBlcDecodeFlags c1 c2
            blcFreqAuxCap <- if freqCap then 1 else 0
            blcDynCap <- if dynCap then 1 else 0
            blcVblankCap <- if vbCap then 1 else 0
            blcHybrid <- if hybrid then 1 else 0
            if not auxSet then
                if hybrid then blcEn <- if auxEn then 1 else 0
                0
            else
                blcLsb <- if lsb then 1 else 0
                blcEn <- if auxEn then 1 else 0
                blcMax <- maxLvl
                blcReady <- 1
                1
    let mdEdpAuxBlcProbeFreq targetHz =
        if blcReady = 0 || blcFreqAuxCap = 0 || targetHz <= 0 then struct (0, 0, 0)
        else
            let struct (nPn, rMin, rMax, _, _) = dpcdReadN edpDpcdPwmgenBitCountCapMin 2
            let struct (pnOk, pnMin, pnMax) =
                if nPn >= 2 then edpAuxBlcDecodePwmgenRange rMin rMax else struct (false, 0, 0)
            if not pnOk then struct (0, 0, 0)
            else
                let struct (nLo, l0, l1, l2, _) = dpcdReadN edpDpcdBacklightFreqCapMinMsb 3
                let capMin = if nLo >= 3 then edpAuxBlcDecodeFreqCap l0 l1 l2 else -1
                let struct (nHi, h0, h1, h2, _) = dpcdReadN edpDpcdBacklightFreqCapMaxMsb 3
                let capMax = if nHi >= 3 then edpAuxBlcDecodeFreqCap h0 h1 h2 else -1
                if capMin < 0 || capMax < 0 then struct (0, 0, 0)
                else
                    let struct (fitOk, pn, f) = edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMin capMax
                    if fitOk then struct (1, pn, f) else struct (0, 0, 0)
    let mdEdpAuxBlcSetFreq pn freqSet =
        if blcReady = 0 || blcFreqAuxCap = 0 || pn < 0 || pn > 16 then 0
        else
            let encF = edpAuxBlcEncodeFreqSet freqSet
            if encF < 0 then 0
            else
                let prevPn = dpcdRead1 edpDpcdPwmgenBitCount
                let prevFreq = dpcdRead1 edpDpcdBacklightFreqSet
                if prevPn < 0 || prevFreq < 0 then
                    blcFreqSet <- 0; blcPwmPn <- 0; 0
                else
                    let oldPn = prevPn &&& edpPwmgenBitCountMask
                    let oldF = prevFreq &&& 0xFF
                    let targetPn = pn &&& edpPwmgenBitCountMask
                    if dpcdWrite1 edpDpcdPwmgenBitCount targetPn <> 1 then
                        blcFreqSet <- 0; blcPwmPn <- 0; 0
                    else
                        let rbPn = dpcdRead1 edpDpcdPwmgenBitCount
                        if not (edpAuxBlcPwmgenMatches rbPn pn) then
                            let _ = dpcdWrite1 edpDpcdPwmgenBitCount oldPn
                            blcFreqSet <- 0; blcPwmPn <- 0; 0
                        elif dpcdWrite1 edpDpcdBacklightFreqSet encF <> 1 then
                            let _ = dpcdWrite1 edpDpcdPwmgenBitCount oldPn
                            blcFreqSet <- 0; blcPwmPn <- 0; 0
                        else
                            let curMode = dpcdRead1 edpDpcdBacklightModeSet
                            let nextMode = edpAuxBlcFreqEnVal curMode true
                            if nextMode < 0 ||
                               (nextMode <> (curMode &&& 0xFF) &&
                                dpcdWrite1 edpDpcdBacklightModeSet nextMode <> 1) then
                                let _ = dpcdWrite1 edpDpcdBacklightFreqSet oldF
                                let _ = dpcdWrite1 edpDpcdPwmgenBitCount oldPn
                                blcFreqSet <- 0; blcPwmPn <- 0; 0
                            else
                                blcFreqSet <- encF; blcPwmPn <- pn; 1
    let mdEdpAuxBlcSetDynamic enable =
        if blcReady = 0 then 0
        elif enable && blcDynCap = 0 then 0
        else
            let curMode = dpcdRead1 edpDpcdBacklightModeSet
            let nextMode = edpAuxBlcDynamicVal curMode (blcDynCap = 1) enable
            if nextMode < 0 then 0
            elif nextMode = (curMode &&& 0xFF) then 1
            elif dpcdWrite1 edpDpcdBacklightModeSet nextMode = 1 then 1
            else 0
    let mdEdpAuxBlcSetPct pct =
        if blcReady = 0 then 0
        else
            let p = if pct < 0 then 0 elif pct > 100 then 100 else pct
            let lsb = blcLsb = 1
            let level = edpAuxBlcLevelFromPct p lsb
            let struct (msb, lo, nBytes) = edpAuxBlcEncodeBrightness level lsb
            if edpAuxDpcdWrite2 0 edpDpcdBacklightBrightnessMsb msb lo nBytes auxRead auxWrite noDelay then 1 else 0
    let mdEdpAuxBlcEnableEx enable freqAuxEn vblankSync =
        if blcReady = 0 then 0
        else
            let wantFreq = freqAuxEn && blcFreqAuxCap = 1
            let wantVblank = vblankSync && blcVblankCap = 1
            let modeOk =
                if not enable then 1
                else
                    let curMode = dpcdRead1 edpDpcdBacklightModeSet
                    let nextMode = edpAuxBlcModeValEx curMode true wantFreq false
                    if nextMode < 0 then 0
                    elif nextMode = (curMode &&& 0xFF) then 1
                    elif dpcdWrite1 edpDpcdBacklightModeSet nextMode = 1 then 1
                    else 0
            if modeOk = 0 then 0
            elif blcEn = 0 then 1
            else
                let curCtl = dpcdRead1 edpDpcdDisplayControl
                let nextCtl = edpAuxBlcDisplayCtlValEx curCtl enable wantVblank
                if nextCtl < 0 then 0
                elif nextCtl = (curCtl &&& 0xFF) then 1
                elif dpcdWrite1 edpDpcdDisplayControl nextCtl = 1 then 1
                else 0
    let mdEdpAuxBlcOnEx vblankSync =
        if mdEdpAuxBlcProbe () = 1 then
            let curMode = dpcdRead1 edpDpcdBacklightModeSet
            let curCtl = if blcEn = 1 then dpcdRead1 edpDpcdDisplayControl else edpBlcEnable
            let alreadyDpcd = curMode >= 0 && (curMode &&& edpBlcModeMask) = edpBlcModeDpcd
            let alreadyOn = curCtl >= 0 && (blcEn = 0 || (curCtl &&& edpBlcEnable) <> 0)
            let wantVblank = vblankSync && blcVblankCap = 1
            let preserveBios c721 =
                if c721 < 0 || (c721 &&& edpBlcFreqAuxSetEn) = 0 then false
                else
                    let rawF = dpcdRead1 edpDpcdBacklightFreqSet
                    if rawF < 0 then true
                    elif edpAuxBlcHasValidBiosFreq c721 rawF then
                        blcFreqSet <- edpAuxBlcDecodeFreqSet rawF
                        let rawPn = dpcdRead1 edpDpcdPwmgenBitCount
                        if rawPn >= 0 then
                            let pn = rawPn &&& edpPwmgenBitCountMask
                            if pn <= 16 then blcPwmPn <- pn
                        true
                    else false
            if alreadyDpcd && alreadyOn then
                let freqKeep =
                    if blcFreqAuxCap = 1 && vbtHz = 0 then preserveBios curMode
                    else (curMode &&& edpBlcFreqAuxSetEn) <> 0
                let nB = if blcLsb = 1 then 2 else 1
                let struct (n, b0, b1, _, _) = dpcdReadN edpDpcdBacklightBrightnessMsb nB
                if n >= nB then 1
                elif mdEdpAuxBlcSetPct 100 = 1 then
                    mdEdpAuxBlcEnableEx true freqKeep wantVblank
                else 0
            else
                let freqOk =
                    if blcFreqAuxCap = 1 && vbtHz > 0 then
                        let struct (fitOk, pn, f) = mdEdpAuxBlcProbeFreq vbtHz
                        if fitOk = 1 then mdEdpAuxBlcSetFreq pn f = 1 else false
                    elif blcFreqAuxCap = 1 && curMode >= 0 then
                        preserveBios curMode
                    else false
                if mdEdpAuxBlcSetPct 100 = 1 then mdEdpAuxBlcEnableEx true freqOk wantVblank else 0
        else 0
    let hybridPanelPowerOff () =
        ppCtlReg <- 0x00000007
        ppCtlReg <- ppCtlReg &&& ~~~4
        if (blcReady = 1 || blcHybrid = 1) && blcEn = 1 then
            let struct (ok, c720, _, _, _) = edpAuxDpcdRead4 0 edpDpcdDisplayControl 1 auxRead auxWrite noDelay
            if ok then
                let nextCtl = edpAuxBlcDisplayCtlVal c720 false
                if nextCtl >= 0 && nextCtl <> (c720 &&& 0xFF) then
                    let _ = edpAuxDpcdWrite2 0 edpDpcdDisplayControl nextCtl 0 1 auxRead auxWrite noDelay
                    ()
        ppCtlReg <- ppCtlReg &&& ~~~5

    // --- 2a. mdEdpAuxBlcOnEx + VBT frequency edge cases + vblankSync opt-in ---
    // vbtBlcHz = 0 with stale 0x721[3] and 0x728 = 0 -> skips freq set, clears stale 0x721[3], still lights backlight.
    resetDpcd(); resetCounters(); dpcd.[0x721] <- 0x08; dpcd.[0x728] <- 0x00; vbtHz <- 0
    let onZeroOk =
        mdEdpAuxBlcOnEx false = 1 &&
        write724Count = 0 && write728Count = 0 &&
        blcFreqSet = 0 && blcPwmPn = 0 &&
        dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x01 &&
        dpcd.[0x722] = 0xFF && dpcd.[0x723] = 0xFF

    // vbtBlcHz below min freq cap (min freq = 270 Hz via capMax = 100000, target = 100 Hz).
    resetDpcd(); resetCounters()
    dpcd.[0x72D] <- 0x01; dpcd.[0x72E] <- 0x86; dpcd.[0x72F] <- 0xA0
    vbtHz <- 100
    let onBelowMinOk =
        mdEdpAuxBlcOnEx false = 1 &&
        write724Count = 0 && write728Count = 0 &&
        blcFreqSet = 0 && blcPwmPn = 0 &&
        dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x01

    // vbtBlcHz above max freq cap (max freq = 270 Hz via capMin = 100000, target = 1000 Hz).
    resetDpcd(); resetCounters()
    dpcd.[0x72A] <- 0x01; dpcd.[0x72B] <- 0x86; dpcd.[0x72C] <- 0xA0
    vbtHz <- 1000
    let onAboveMaxOk =
        mdEdpAuxBlcOnEx false = 1 &&
        write724Count = 0 && write728Count = 0 &&
        blcFreqSet = 0 && blcPwmPn = 0 &&
        dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x01

    // Unreachable pre-divider: (1) pnMin=pnMax=16 at 1000 Hz; (2) tight gap [65537..65538] with pn=8..16.
    resetDpcd(); resetCounters()
    dpcd.[0x725] <- 0x10; dpcd.[0x726] <- 0x10; vbtHz <- 1000
    let struct (unr1, _, _) =
        if mdEdpAuxBlcProbe () = 1 then mdEdpAuxBlcProbeFreq vbtHz else struct (1, 0, 0)
    resetDpcd(); resetCounters()
    dpcd.[0x72A] <- 0x01; dpcd.[0x72B] <- 0x00; dpcd.[0x72C] <- 0x01
    dpcd.[0x72D] <- 0x01; dpcd.[0x72E] <- 0x00; dpcd.[0x72F] <- 0x02
    vbtHz <- 412
    let struct (unr2, _, _) =
        if mdEdpAuxBlcProbe () = 1 then mdEdpAuxBlcProbeFreq vbtHz else struct (1, 0, 0)
    let onUnreachOk = unr1 = 0 && unr2 = 0

    // Valid 200 Hz: vblankSync = false (default) vs true (with cap) vs true (without cap).
    resetDpcd(); resetCounters(); vbtHz <- 200
    let onValidNoVbOk =
        mdEdpAuxBlcOnEx false = 1 &&
        blcPwmPn = 16 && blcFreqSet = 2 &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2 &&
        dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x01
    resetDpcd(); resetCounters(); vbtHz <- 200
    let onValidVbOk =
        mdEdpAuxBlcOnEx true = 1 &&
        blcPwmPn = 16 && blcFreqSet = 2 &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2 &&
        dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x81
    resetDpcd(); resetCounters(); dpcd.[0x702] <- 0x66; vbtHz <- 200 // clear vblank cap 0x702[7]
    let onValidVbGatedOk =
        mdEdpAuxBlcOnEx true = 1 &&
        blcVblankCap = 0 && dpcd.[0x720] = 0x01
    // Invalid SetFreq args must fail with zero writes.
    resetDpcd(); resetCounters(); vbtHz <- 200
    let _ = mdEdpAuxBlcProbe ()
    let badFreqArgsOk =
        mdEdpAuxBlcSetFreq -1 2 = 0 &&
        mdEdpAuxBlcSetFreq 17 2 = 0 &&
        mdEdpAuxBlcSetFreq 16 0 = 0 &&
        mdEdpAuxBlcSetFreq 16 256 = 0 &&
        auxWriteCount = 0
    let onPathOk =
        onZeroOk && onBelowMinOk && onAboveMaxOk && onUnreachOk &&
        onValidNoVbOk && onValidVbOk && onValidVbGatedOk && badFreqArgsOk

    // --- 2b. Hybrid-panel intelPanelPowerOff (0x720[0] clear, RMW preserve, -1/AUX error safe) ---
    resetDpcd(); resetCounters()
    dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0x01 // TCON adj + PWM-pin + AUX enable
    dpcd.[0x720] <- 0xD7                       // bit 0 set + unrelated bits [7,6,4,2,1]
    let hybProbe = mdEdpAuxBlcProbe ()
    hybridPanelPowerOff ()
    let hybClearOk =
        hybProbe = 0 && blcReady = 0 && blcHybrid = 1 && blcEn = 1 &&
        dpcd.[0x720] = 0xD6 && write720Count = 1 && ppCtlReg = 0x00000002
    // Already cleared -> zero write to 0x720.
    resetCounters()
    hybridPanelPowerOff ()
    let hybSkipOk = dpcd.[0x720] = 0xD6 && write720Count = 0 && ppCtlReg = 0x00000002
    // AUX errors (-1, timeout, NACK) -> safe no-crash, 0x720 untouched, panel power-off still finishes.
    dpcd.[0x720] <- 0xD7
    resetCounters(); auxForce <- -1; hybridPanelPowerOff ()
    let hybUnrdOk = dpcd.[0x720] = 0xD7 && write720Count = 0 && ppCtlReg = 0x00000002
    resetCounters(); auxForce <- 2; hybridPanelPowerOff ()
    let hybToutOk = dpcd.[0x720] = 0xD7 && write720Count = 0 && ppCtlReg = 0x00000002
    resetCounters(); auxForce <- 4; hybridPanelPowerOff ()
    let hybNackOk = dpcd.[0x720] = 0xD7 && write720Count = 0 && ppCtlReg = 0x00000002
    // auxEn = 0 -> zero AUX traffic during power-off.
    resetDpcd(); resetCounters()
    dpcd.[0x701] <- 0x01; dpcd.[0x702] <- 0x01
    let _ = mdEdpAuxBlcProbe ()
    resetCounters()
    hybridPanelPowerOff ()
    let hybNoEnOk = blcEn = 0 && auxReadCount = 0 && auxWriteCount = 0 && ppCtlReg = 0x00000002
    let hybridOffOk = hybClearOk && hybSkipOk && hybUnrdOk && hybToutOk && hybNackOk && hybNoEnOk

    // --- 2c. Dynamic backlight (0x702[6] / 0x721[4]) capability gating & enable/disable ---
    resetDpcd(); resetCounters(); dpcd.[0x702] <- 0xA6; dpcd.[0x721] <- 0x1A // no dynamic cap, sticky bit 4
    let _ = mdEdpAuxBlcProbe ()
    let dynNoCapEn = mdEdpAuxBlcSetDynamic true
    let dynNoCapEnWrites = write721Count
    let dynNoCapDis = mdEdpAuxBlcSetDynamic false
    let dynNoCapOk =
        blcDynCap = 0 && dynNoCapEn = 0 && dynNoCapEnWrites = 0 &&
        dynNoCapDis = 1 && dpcd.[0x721] = 0x0A && write721Count = 1
    resetDpcd(); resetCounters(); dpcd.[0x702] <- 0xE6; dpcd.[0x721] <- 0x0A // dynamic cap present
    let _ = mdEdpAuxBlcProbe ()
    let dEn1 = mdEdpAuxBlcSetDynamic true
    let dEn1Val = dpcd.[0x721]
    let dEn1W = write721Count
    let dEn2 = mdEdpAuxBlcSetDynamic true
    let dEn2W = write721Count
    let dDis1 = mdEdpAuxBlcSetDynamic false
    let dDis1W = write721Count
    let dDis2 = mdEdpAuxBlcSetDynamic false
    let dDis2W = write721Count
    let dynCapOk =
        blcDynCap = 1 &&
        dEn1 = 1 && dEn1W = 1 && dEn1Val = 0x1A &&
        dEn2 = 1 && dEn2W = 1 &&
        dDis1 = 1 && dDis1W = 2 && dpcd.[0x721] = 0x0A &&
        dDis2 = 1 && dDis2W = 2
    // AUX read/write failure on 0x721 preserves DPCD byte and returns 0.
    resetCounters(); failReadAddr <- edpDpcdBacklightModeSet
    let dynRdErr = mdEdpAuxBlcSetDynamic true
    resetCounters(); failWriteAddr <- edpDpcdBacklightModeSet
    let dynWrErr = mdEdpAuxBlcSetDynamic true
    let dynErrOk = dynRdErr = 0 && dynWrErr = 0 && dpcd.[0x721] = 0x0A
    let dynamicOk = dynNoCapOk && dynCapOk && dynErrOk

    // --- 2d. DP_EDP_PWMGEN_BIT_COUNT (0x724) writeback failure rollback ---
    // Case 1: pre-read 0x724 fails -> zero writes, freqSet=0, pwmPn=0.
    resetDpcd(); resetCounters()
    let _ = mdEdpAuxBlcProbe ()
    failReadAddr <- edpDpcdPwmgenBitCount
    let rbPreOk =
        mdEdpAuxBlcSetFreq 16 2 = 0 && auxWriteCount = 0 && blcFreqSet = 0 && blcPwmPn = 0

    // Case 2: write 0x724 fails (NACK) -> 0x724/0x728 untouched, freqSet=0, pwmPn=0.
    resetDpcd(); resetCounters()
    let _ = mdEdpAuxBlcProbe ()
    failWriteAddr <- edpDpcdPwmgenBitCount
    let rbWrFailOk =
        mdEdpAuxBlcSetFreq 16 2 = 0 &&
        dpcd.[0x724] = 0x0C && dpcd.[0x728] = 0x05 &&
        write728Count = 0 && blcFreqSet = 0 && blcPwmPn = 0

    // Case 3: write 0x724 succeeds but readback mismatches (clamped to 0x0A) -> rolled back to 0x0C.
    resetDpcd(); resetCounters()
    let _ = mdEdpAuxBlcProbe ()
    clamp724Val <- 0x0A; clamp724Once <- true
    let oldClampOk =
        mdEdpAuxBlcSetFreq 16 2 = 0 &&
        dpcd.[0x724] = 0x0C && dpcd.[0x728] = 0x05 &&
        write724Count = 2 && write728Count = 0 &&
        blcFreqSet = 0 && blcPwmPn = 0
    // Readback AUX error (-1 / NACK on 2nd read of 0x724) -> rolls back 0x724 cleanly to 0x0C.
    resetDpcd(); resetCounters()
    let _ = mdEdpAuxBlcProbe ()
    failNthReadAddr <- edpDpcdPwmgenBitCount; failNthReadSkip <- 1
    let rbReadErrOk =
        mdEdpAuxBlcSetFreq 16 2 = 0 &&
        dpcd.[0x724] = 0x0C && dpcd.[0x728] = 0x05 &&
        write724Count = 2 && write728Count = 0 &&
        blcFreqSet = 0 && blcPwmPn = 0

    // Case 4: 0x724 write+readback succeed, 0x728 write fails -> rolls back 0x724 to 0x0C.
    resetDpcd(); resetCounters()
    let _ = mdEdpAuxBlcProbe ()
    failWriteAddr <- edpDpcdBacklightFreqSet
    let rbFreqFailOk =
        mdEdpAuxBlcSetFreq 16 2 = 0 &&
        dpcd.[0x724] = 0x0C && dpcd.[0x728] = 0x05 &&
        write724Count = 2 && blcFreqSet = 0 && blcPwmPn = 0

    // Case 5: 0x724 + 0x728 succeed, 0x721 write fails -> rolls back BOTH 0x728 and 0x724.
    resetDpcd(); resetCounters()
    let _ = mdEdpAuxBlcProbe ()
    failWriteAddr <- edpDpcdBacklightModeSet
    let rbModeFailOk =
        mdEdpAuxBlcSetFreq 16 2 = 0 &&
        dpcd.[0x724] = 0x0C && dpcd.[0x728] = 0x05 &&
        write724Count = 2 && write728Count = 2 &&
        blcFreqSet = 0 && blcPwmPn = 0

    // Case 6: mdEdpAuxBlcOnEx falls back cleanly when SetFreq fails (0x724 rollback, 0x721[3]=0, BL on).
    resetDpcd(); resetCounters(); vbtHz <- 200
    failNthReadAddr <- edpDpcdPwmgenBitCount; failNthReadSkip <- 1
    let rbOnFallbackOk =
        mdEdpAuxBlcOnEx true = 1 &&
        dpcd.[0x724] = 0x0C && dpcd.[0x728] = 0x05 &&
        blcFreqSet = 0 && blcPwmPn = 0 &&
        dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x81 && dpcd.[0x722] = 0xFF
    let pwmRollbackOk =
        rbPreOk && rbWrFailOk && oldClampOk && rbReadErrOk &&
        rbFreqFailOk && rbModeFailOk && rbOnFallbackOk

    // --- 3. Mock-MMIO adPowerGet / adPowerPut across pwSkl (PW_2) and displayVer >= 12 (AUD_PIN_BUF_CTL) ---
    let regPwrCtl = 0x45404
    let regAudFreqCntrl = 0x65900
    let regAudPinBufCtl = 0x48414
    let regAudCfg0 = 0x65000
    let regAudVld = 0x650C0
    let regTransConfB = sklTransConfReg false 1
    let regTransConfC = sklTransConfReg false 2
    let mmio = System.Collections.Generic.Dictionary<int, int>()
    let logs = System.Collections.Generic.List<string>()
    let mutable curVer = 9
    let mutable curWells = 3 // pwSkl
    let mutable freqWrCount = 0
    let mutable pinBufWrCount = 0
    let mutable pwrWrCount = 0
    let mutable aPowerRefs = 0
    let mutable aWellOwned = false
    let mutable aFreqCntrl = -1
    let mutable aInit = false
    let aSlots = [| -1; -1; -1; -1 |]
    let aActiveSlots () =
        let mutable n = 0
        for t = 0 to 3 do if aSlots.[t] >= 0 then n <- n + 1
        n
    let mRd r = if mmio.ContainsKey r then mmio.[r] else 0
    let mWr r v =
        if r = regAudFreqCntrl then freqWrCount <- freqWrCount + 1
        elif r = regAudPinBufCtl then pinBufWrCount <- pinBufWrCount + 1
        elif r = regPwrCtl then pwrWrCount <- pwrWrCount + 1
        if r = regPwrCtl then
            let idx = audioPowerWellIdx curWells
            let reqBit = 1 <<< (2 * idx + 1)
            let stBit = 1 <<< (2 * idx)
            mmio.[r] <- if (v &&& reqBit) <> 0 then v ||| stBit else v &&& ~~~stBit
        else mmio.[r] <- v
    let pipesBcActive pwrCtl =
        if audioWellIsOn pwrCtl curWells && curWells = 3 then
            let cb = mRd regTransConfB
            let cc = mRd regTransConfC
            cb = -1 || cc = -1 || (cb &&& 0xC0000000) <> 0 || (cc &&& 0xC0000000) <> 0
        else false
    let mdWellOn idx =
        let cur = mRd regPwrCtl
        if cur = -1 then 0
        else
            mWr regPwrCtl (cur ||| (1 <<< (2 * idx + 1)))
            if ((mRd regPwrCtl) &&& (1 <<< (2 * idx))) <> 0 then 1 else 0
    let mdWellOff idx =
        let cur = mRd regPwrCtl
        if cur = -1 then 0
        elif (cur &&& (1 <<< (2 * idx + 1))) = 0 then 1
        else
            mWr regPwrCtl (cur &&& ~~~(1 <<< (2 * idx + 1)))
            if ((mRd regPwrCtl) &&& (1 <<< (2 * idx))) = 0 then 1 else 0
    let adInitOnce () =
        if not aInit then
            let pwr = if curVer >= 12 then 0 else mRd regPwrCtl
            if audioFreqCntrlShouldCapture curVer pwr curWells then
                aInit <- true
                let saved = if curVer >= 12 then audFreqGen12Val else mRd regAudFreqCntrl
                aFreqCntrl <- audioFreqCntrlVal curVer saved
    let adAcquireWell idx =
        let pwrBefore = mRd regPwrCtl
        if pwrBefore = -1 then 0
        else
            let reqBit = 1 <<< (2 * idx + 1)
            let stateBit = 1 <<< (2 * idx)
            let wasRequested = (pwrBefore &&& reqBit) <> 0
            let wasOn = (pwrBefore &&& stateBit) <> 0
            let ok = mdWellOn idx
            if ok = 1 then
                if curWells = 3 && not wasRequested && not wasOn then aWellOwned <- true
                1
            else 0
    let adMaybeReleaseWell () =
        if audioShouldReleaseWell curWells aWellOwned aPowerRefs (aActiveSlots ()) false then
            let pwrCtl = mRd regPwrCtl
            if pwrCtl <> -1 && not (pipesBcActive pwrCtl) then
                let idx = audioPowerWellIdx curWells
                if audioWellDisableVal pwrCtl curWells = -1 then aWellOwned <- false
                elif mdWellOff idx = 1 then aWellOwned <- false
    let adPowerGet () =
        if aPowerRefs > 0 then
            aPowerRefs <- audioPowerRefNext aPowerRefs 1
        else
            let idx = audioPowerWellIdx curWells
            if adAcquireWell idx = 1 then
                adInitOnce ()
                if aFreqCntrl <> -1 then mWr regAudFreqCntrl aFreqCntrl
                if audioHasPinBufCtl curVer then
                    let curBuf = mRd regAudPinBufCtl
                    if curBuf <> -1 then mWr regAudPinBufCtl (curBuf ||| (1 <<< 31))
                aPowerRefs <- audioPowerRefNext aPowerRefs 1
            else
                logs.Add "[AUDIO] power well unavailable for get_power\n"
    let adPowerPut () =
        aPowerRefs <- audioPowerRefNext aPowerRefs -1
        if aPowerRefs = 0 then adMaybeReleaseWell ()
    let mdAudioOff s =
        for t = 0 to 3 do
            if aSlots.[t] = s then
                if audioWellReady (mRd regPwrCtl) curWells then
                    let cfg = mRd (regAudCfg0 + t * 0x100)
                    if cfg <> -1 then mWr (regAudCfg0 + t * 0x100) (audioOffCfgVal cfg true)
                    let vld = mRd regAudVld
                    if vld <> -1 then mWr regAudVld (vld &&& ~~~(5 <<< (4 * t)))
                aSlots.[t] <- -1
                adMaybeReleaseWell ()
    let resetAudio ver wells =
        curVer <- ver; curWells <- wells
        freqWrCount <- 0; pinBufWrCount <- 0; pwrWrCount <- 0
        aPowerRefs <- 0; aWellOwned <- false; aFreqCntrl <- -1; aInit <- false
        for t = 0 to 3 do aSlots.[t] <- -1
        logs.Clear(); mmio.Clear()
        mmio.[regTransConfB] <- 0; mmio.[regTransConfC] <- 0
        mmio.[regAudCfg0] <- 0; mmio.[regAudVld] <- 0

    // 3a. pwSkl: off -> get -> re-entrant get -> put -> put -> underflow put
    resetAudio 9 3
    mmio.[regPwrCtl] <- 0x00000001
    mmio.[regAudFreqCntrl] <- 0x00004010
    mmio.[regAudPinBufCtl] <- 0x00000022
    adPowerGet ()
    let sklG1 =
        aPowerRefs = 1 && aWellOwned && mRd regPwrCtl = 0x0000000D &&
        freqWrCount = 1 && mRd regAudFreqCntrl = 0x00004010 &&
        pinBufWrCount = 0 && mRd regAudPinBufCtl = 0x00000022
    adPowerGet ()
    let sklG2 = aPowerRefs = 2 && freqWrCount = 1 && pwrWrCount = 1 && pinBufWrCount = 0
    adPowerPut ()
    let sklP1 = aPowerRefs = 1 && aWellOwned && mRd regPwrCtl = 0x0000000D
    adPowerPut ()
    let sklP2 = aPowerRefs = 0 && not aWellOwned && mRd regPwrCtl = 0x00000001
    adPowerPut ()
    let sklUnderflow = aPowerRefs = 0 && not aWellOwned && mRd regPwrCtl = 0x00000001 && pwrWrCount = 2

    // 3b. pwSkl: pre-on PW_2 -> WellOwned stays false, put leaves PW_2 on.
    resetAudio 9 3
    mmio.[regPwrCtl] <- 0x0000000D; mmio.[regAudFreqCntrl] <- 0x00004010
    adPowerGet (); adPowerPut ()
    let sklPreOn = aPowerRefs = 0 && not aWellOwned && mRd regPwrCtl = 0x0000000D && pwrWrCount = 1

    // 3c. pwSkl: unreadable -1 on get and put; unreadable AUD_FREQ_CNTRL skips write.
    resetAudio 9 3; mmio.[regPwrCtl] <- -1
    adPowerGet ()
    let sklGetUnrd =
        aPowerRefs = 0 && not aWellOwned && freqWrCount = 0 && pinBufWrCount = 0 &&
        logs.Contains "[AUDIO] power well unavailable for get_power\n"
    resetAudio 9 3; mmio.[regPwrCtl] <- 0x00000001; mmio.[regAudFreqCntrl] <- -1
    adPowerGet ()
    let sklFreqUnrd = aPowerRefs = 1 && aWellOwned && freqWrCount = 0
    mmio.[regPwrCtl] <- -1; pwrWrCount <- 0
    adPowerPut ()
    let sklPutUnrd = aPowerRefs = 0 && aWellOwned && pwrWrCount = 0

    // 3d. pwSkl: WellOwned symmetry with active audio slot (get -> put holds PW_2 -> mdAudioOff releases).
    resetAudio 9 3; mmio.[regPwrCtl] <- 0x0000000D; mmio.[regAudFreqCntrl] <- 0x00004010
    aSlots.[0] <- 0; aWellOwned <- true
    adPowerGet (); adPowerPut ()
    let sklSymHold = aPowerRefs = 0 && aWellOwned && mRd regPwrCtl = 0x0000000D
    mdAudioOff 0
    let sklSymRel = not aWellOwned && mRd regPwrCtl = 0x00000001

    // 3e. pwTgl (displayVer 12, PW_3): AUD_FREQ_CNTRL = audFreqGen12Val, AUD_PIN_BUF_CTL[31] RMW, WellOwned false.
    resetAudio 12 1
    mmio.[regPwrCtl] <- 0x00000005 // PW_1 + PW_2 on, PW_3 off
    mmio.[regAudPinBufCtl] <- 0x00000055
    adPowerGet ()
    let tglG1 =
        aPowerRefs = 1 && not aWellOwned && mRd regPwrCtl = 0x00000035 &&
        freqWrCount = 1 && mRd regAudFreqCntrl = audFreqGen12Val &&
        pinBufWrCount = 1 && mRd regAudPinBufCtl = (0x80000055)
    adPowerGet ()
    let tglG2 = aPowerRefs = 2 && freqWrCount = 1 && pinBufWrCount = 1
    adPowerPut (); adPowerPut (); adPowerPut ()
    let tglPut = aPowerRefs = 0 && not aWellOwned && mRd regPwrCtl = 0x00000035
    // pwTgl with AUD_PIN_BUF_CTL = -1 -> skips write, still bumps PowerRefs.
    resetAudio 12 1
    mmio.[regPwrCtl] <- 0x00000005; mmio.[regAudPinBufCtl] <- -1
    adPowerGet ()
    let tglPinUnrd = aPowerRefs = 1 && pinBufWrCount = 0 && freqWrCount = 1
    // pwTgl with PWR_WELL_CTL2 = -1 -> fails cleanly, zero writes.
    resetAudio 12 1; mmio.[regPwrCtl] <- -1
    adPowerGet ()
    let tglPwrUnrd =
        aPowerRefs = 0 && freqWrCount = 0 && pinBufWrCount = 0 &&
        logs.Contains "[AUDIO] power well unavailable for get_power\n"

    // 3f. pwXelpd (displayVer 13, PW_2): sets AUD_PIN_BUF_CTL[31] preserving bits [30:0], WellOwned false.
    resetAudio 13 2
    mmio.[regPwrCtl] <- 0x00000001; mmio.[regAudPinBufCtl] <- 0x00000019
    adPowerGet (); adPowerPut ()
    let xelpdOk =
        aPowerRefs = 0 && not aWellOwned && mRd regPwrCtl = 0x0000000D &&
        pinBufWrCount = 1 && mRd regAudPinBufCtl = 0x80000019

    let powerGetPutOk =
        sklG1 && sklG2 && sklP1 && sklP2 && sklUnderflow &&
        sklPreOn && sklGetUnrd && sklFreqUnrd && sklPutUnrd &&
        sklSymHold && sklSymRel &&
        tglG1 && tglG2 && tglPut && tglPinUnrd && tglPwrUnrd && xelpdOk

    pureOk && onPathOk && hybridOffOk && dynamicOk && pwmRollbackOk && powerGetPutOk

// Wave 16:
//  1. Mock-MMIO adInitOnce: AUD_TS_CDCLK_M/N on displayVer >= 13 for mdCdclk > 0
//     vs 0 / <400 / -1 (no invalid ratio / overflow), idempotency, displayVer < 13
//     gating, and -1 register guards on PWR_WELL_CTL2 / AUD_FREQ_CNTRL.
//  2. Mock-MMIO adRequest + mdAudioService endpoint disconnect (m = -2) on pwSkl
//     (PW_2), verifying PowerRefs reset, adMaybeReleaseWell trigger, and WellOwned
//     symmetry across active slot / pipe B / pre-owned / unreadable -1 cases.
//  3. Mock-DPCD BIOS 0x721[3] / 0x728 preservation & alreadyDpcd && alreadyOn
//     brightness keep/restore parity across intelAuxBlcInit and mdEdpAuxBlcOnEx.
let checkGen9Wave16 () =
    // --- 0. Pure Wave 16 helper assertions ---
    let pureOk =
        edpAuxBlcHasValidBiosFreq 0x0A 0x05 &&
        edpAuxBlcHasValidBiosFreq 0x08 0x01 &&
        edpAuxBlcHasValidBiosFreq 0x08 0xFF &&
        not (edpAuxBlcHasValidBiosFreq 0x08 0x00) &&
        not (edpAuxBlcHasValidBiosFreq 0x02 0x05) &&
        not (edpAuxBlcHasValidBiosFreq -1 0x05) &&
        not (edpAuxBlcHasValidBiosFreq 0x0A -1) &&
        audioTsCdclkN 0 = -1 &&
        audioTsCdclkN -1 = -1 &&
        audioTsCdclkN 399 = -1 &&
        audioTsCdclkN 400 = 1 &&
        audioTsCdclkN 172800 = 432 &&
        audioTsCdclkN 307200 = 768 &&
        audioTsCdclkN 652800 = 1632

    // --- 1. Mock-MMIO adInitOnce & adRequest / endpoint disconnect (m = -2) ---
    let regPwrCtl = 0x45404
    let regAudFreqCntrl = 0x65900
    let regAudPinBufCtl = 0x48414
    let regAudTsCdclkM = 0x65EA0
    let regAudTsCdclkN = 0x65EA4
    let regAudCfg0 = 0x65000
    let regAudVld = 0x650C0
    let regTransConfB = sklTransConfReg false 1
    let regTransConfC = sklTransConfReg false 2
    let adGetPower = 1
    let adPutPower = 2
    let adSyncRate = 3
    let mmio = System.Collections.Generic.Dictionary<int, int>()
    let mutable curVer = 9
    let mutable curWells = 3
    let mutable curCdclk = 0
    let mutable tsMWrCount = 0
    let mutable tsNWrCount = 0
    let mutable freqRdCount = 0
    let mutable freqWrCount = 0
    let mutable pwrWrCount = 0
    let mutable cfgWrCount = 0
    let mutable aPowerRefs = 0
    let mutable aWellOwned = false
    let mutable aFreqCntrl = -1
    let mutable aInit = false
    let aSlots = [| -1; -1; -1; -1 |]
    let aRates = [| 0; 0; 0; 0 |]
    let aActiveSlots () =
        let mutable n = 0
        for t = 0 to 3 do if aSlots.[t] >= 0 then n <- n + 1
        n
    let mRd r =
        if r = regAudFreqCntrl then freqRdCount <- freqRdCount + 1
        if mmio.ContainsKey r then mmio.[r] else 0
    let mWr r v =
        if r = regAudTsCdclkM then tsMWrCount <- tsMWrCount + 1
        elif r = regAudTsCdclkN then tsNWrCount <- tsNWrCount + 1
        elif r = regAudFreqCntrl then freqWrCount <- freqWrCount + 1
        elif r = regPwrCtl then pwrWrCount <- pwrWrCount + 1
        elif r = regAudCfg0 then cfgWrCount <- cfgWrCount + 1
        if r = regPwrCtl then
            let idx = audioPowerWellIdx curWells
            let reqBit = 1 <<< (2 * idx + 1)
            let stBit = 1 <<< (2 * idx)
            mmio.[r] <- if (v &&& reqBit) <> 0 then v ||| stBit else v &&& ~~~stBit
        else mmio.[r] <- v
    let pipesBcActive pwrCtl =
        if audioWellIsOn pwrCtl curWells && curWells = 3 then
            let cb = mRd regTransConfB
            let cc = mRd regTransConfC
            cb = -1 || cc = -1 || (cb &&& 0xC0000000) <> 0 || (cc &&& 0xC0000000) <> 0
        else false
    let mdWellOn idx =
        let cur = mRd regPwrCtl
        if cur = -1 then 0
        else
            mWr regPwrCtl (cur ||| (1 <<< (2 * idx + 1)))
            if ((mRd regPwrCtl) &&& (1 <<< (2 * idx))) <> 0 then 1 else 0
    let mdWellOff idx =
        let cur = mRd regPwrCtl
        if cur = -1 then 0
        elif (cur &&& (1 <<< (2 * idx + 1))) = 0 then 1
        else
            mWr regPwrCtl (cur &&& ~~~(1 <<< (2 * idx + 1)))
            if ((mRd regPwrCtl) &&& (1 <<< (2 * idx))) = 0 then 1 else 0
    let adInitOnce () =
        if not aInit then
            let pwrCtl = if curVer >= 12 then 0 else mRd regPwrCtl
            if audioFreqCntrlShouldCapture curVer pwrCtl curWells then
                aInit <- true
                let saved = if curVer >= 12 then audFreqGen12Val else mRd regAudFreqCntrl
                aFreqCntrl <- audioFreqCntrlVal curVer saved
                if curVer >= 13 then
                    let tsN = audioTsCdclkN curCdclk
                    if tsN > 0 then
                        mWr regAudTsCdclkN tsN
                        mWr regAudTsCdclkM (60 ||| (1 <<< 31))
    let adAcquireWell idx =
        let pwrBefore = mRd regPwrCtl
        if pwrBefore = -1 then 0
        else
            let reqBit = 1 <<< (2 * idx + 1)
            let stateBit = 1 <<< (2 * idx)
            let wasRequested = (pwrBefore &&& reqBit) <> 0
            let wasOn = (pwrBefore &&& stateBit) <> 0
            if mdWellOn idx = 1 then
                if curWells = 3 && not wasRequested && not wasOn then aWellOwned <- true
                1
            else 0
    let adMaybeReleaseWell () =
        if audioShouldReleaseWell curWells aWellOwned aPowerRefs (aActiveSlots ()) false then
            let pwrCtl = mRd regPwrCtl
            if pwrCtl <> -1 && not (pipesBcActive pwrCtl) then
                let idx = audioPowerWellIdx curWells
                if audioWellDisableVal pwrCtl curWells = -1 then aWellOwned <- false
                elif mdWellOff idx = 1 then aWellOwned <- false
    let adPowerGet () =
        if aPowerRefs > 0 then
            aPowerRefs <- audioPowerRefNext aPowerRefs 1
        else
            let idx = audioPowerWellIdx curWells
            if adAcquireWell idx = 1 then
                adInitOnce ()
                if aFreqCntrl <> -1 then mWr regAudFreqCntrl aFreqCntrl
                if audioHasPinBufCtl curVer then
                    let curBuf = mRd regAudPinBufCtl
                    if curBuf <> -1 then mWr regAudPinBufCtl (curBuf ||| (1 <<< 31))
                aPowerRefs <- audioPowerRefNext aPowerRefs 1
    let adPowerPut () =
        aPowerRefs <- audioPowerRefNext aPowerRefs -1
        if aPowerRefs = 0 then adMaybeReleaseWell ()
    let adRequest m =
        let kind = m &&& 255
        if kind = adGetPower then adPowerGet ()
        elif kind = adPutPower then adPowerPut ()
        elif kind = adSyncRate then
            let port = (m >>> 8) &&& 15
            if port >= 0 && port < 4 && aSlots.[port] >= 0 then
                aRates.[port] <- m >>> 12
                if audioWellReady (mRd regPwrCtl) curWells then
                    mWr regAudCfg0 (m >>> 12)
    let mdAudioService msgs =
        let mutable i = 0
        let mutable m = if i < Array.length msgs then msgs.[i] else -1
        while m >= 0 do
            adRequest m
            i <- i + 1
            m <- if i < Array.length msgs then msgs.[i] else -1
        if m = -2 then
            aPowerRefs <- audioPowerRefNext aPowerRefs 0
            adMaybeReleaseWell ()
    let mdAudioOff s =
        for t = 0 to 3 do
            if aSlots.[t] = s then
                if audioWellReady (mRd regPwrCtl) curWells then
                    let cfg = mRd (regAudCfg0 + t * 0x100)
                    if cfg <> -1 then mWr (regAudCfg0 + t * 0x100) (audioOffCfgVal cfg true)
                    let vld = mRd regAudVld
                    if vld <> -1 then mWr regAudVld (vld &&& ~~~(5 <<< (4 * t)))
                aSlots.[t] <- -1
                adMaybeReleaseWell ()
    let resetAudio ver wells cdclk =
        curVer <- ver; curWells <- wells; curCdclk <- cdclk
        tsMWrCount <- 0; tsNWrCount <- 0; freqRdCount <- 0; freqWrCount <- 0
        pwrWrCount <- 0; cfgWrCount <- 0
        aPowerRefs <- 0; aWellOwned <- false; aFreqCntrl <- -1; aInit <- false
        for t = 0 to 3 do aSlots.[t] <- -1; aRates.[t] <- 0
        mmio.Clear()
        mmio.[regTransConfB] <- 0; mmio.[regTransConfC] <- 0
        mmio.[regAudCfg0] <- 0; mmio.[regAudVld] <- 0

    // 1a. displayVer 13, mdCdclk = 652800 -> writes exact TS_CDCLK N/M, idempotent on repeat call.
    resetAudio 13 2 652800
    adInitOnce ()
    let ts652Ok =
        aInit && aFreqCntrl = audFreqGen12Val &&
        tsNWrCount = 1 && tsMWrCount = 1 &&
        mRd regAudTsCdclkN = 1632 && mRd regAudTsCdclkM = (60 ||| (1 <<< 31))
    curCdclk <- 307200
    adInitOnce ()
    let tsIdemOk = tsNWrCount = 1 && tsMWrCount = 1 && mRd regAudTsCdclkN = 1632

    // 1b. displayVer 13, mdCdclk = 172800 -> N = 432.
    resetAudio 13 2 172800
    adInitOnce ()
    let ts172Ok = aInit && tsNWrCount = 1 && tsMWrCount = 1 && mRd regAudTsCdclkN = 432 && mRd regAudTsCdclkM = (60 ||| (1 <<< 31))

    // 1c. displayVer 13, mdCdclk = 0 / 300 / -1 -> no divide-by-zero, no invalid zero ratio, zero TS writes.
    resetAudio 13 2 0
    adInitOnce ()
    let tsZeroOk = aInit && aFreqCntrl = audFreqGen12Val && tsNWrCount = 0 && tsMWrCount = 0
    resetAudio 13 2 300
    adInitOnce ()
    let tsSmallOk = aInit && aFreqCntrl = audFreqGen12Val && tsNWrCount = 0 && tsMWrCount = 0
    resetAudio 13 2 -1
    adInitOnce ()
    let tsNegOk = aInit && aFreqCntrl = audFreqGen12Val && tsNWrCount = 0 && tsMWrCount = 0

    // 1d. displayVer 12, mdCdclk = 652800 -> no TS_CDCLK writes (display 13+ only).
    resetAudio 12 1 652800
    adInitOnce ()
    let tsVer12Skip = aInit && aFreqCntrl = audFreqGen12Val && tsNWrCount = 0 && tsMWrCount = 0

    // 1e. displayVer 9 (pwSkl), -1 register guards on PWR_WELL_CTL2 and AUD_FREQ_CNTRL.
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- -1
    adInitOnce ()
    let sklPwrGuard = not aInit && aFreqCntrl = -1 && freqRdCount = 0 && tsNWrCount = 0 && tsMWrCount = 0
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- 0x0000000D; mmio.[regAudFreqCntrl] <- -1
    adInitOnce ()
    let sklFreqGuard = aInit && aFreqCntrl = -1 && freqRdCount = 1 && tsNWrCount = 0 && tsMWrCount = 0
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- 0x0000000D; mmio.[regAudFreqCntrl] <- 0x00004010
    adInitOnce ()
    let sklCapOk = aInit && aFreqCntrl = 0x00004010 && tsNWrCount = 0 && tsMWrCount = 0

    let adInitOnceOk =
        ts652Ok && tsIdemOk && ts172Ok && tsZeroOk && tsSmallOk && tsNegOk &&
        tsVer12Skip && sklPwrGuard && sklFreqGuard && sklCapOk

    // 2a. pwSkl: 2x adGetPower via adRequest -> disconnect (m = -2) resets PowerRefs & releases PW_2.
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- 0x00000001; mmio.[regAudFreqCntrl] <- 0x00004010
    mdAudioService [| adGetPower; adGetPower |]
    let discBefore = aPowerRefs = 2 && aWellOwned && mRd regPwrCtl = 0x0000000D
    mdAudioService [| -2 |]
    let discAfter = aPowerRefs = 0 && not aWellOwned && mRd regPwrCtl = 0x00000001

    // 2b. pwSkl: active audio slot holds PW_2 on disconnect (m = -2); mdAudioOff releases PW_2.
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- 0x00000001; mmio.[regAudFreqCntrl] <- 0x00004010
    mdAudioService [| adGetPower |]
    aSlots.[0] <- 0
    mdAudioService [| adSyncRate ||| (48000 <<< 12); -2 |]
    let discHoldSlot = aPowerRefs = 0 && aWellOwned && mRd regPwrCtl = 0x0000000D && aRates.[0] = 48000 && cfgWrCount = 1
    mdAudioOff 0
    let discRelSlot = not aWellOwned && mRd regPwrCtl = 0x00000001

    // 2c. pwSkl: active pipe B holds PW_2 on disconnect (m = -2); pipe B off releases PW_2.
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- 0x00000001; mmio.[regAudFreqCntrl] <- 0x00004010
    mdAudioService [| adGetPower |]
    mmio.[regTransConfB] <- 0xC0000000
    mdAudioService [| -2 |]
    let discHoldPipeB = aPowerRefs = 0 && aWellOwned && mRd regPwrCtl = 0x0000000D
    mmio.[regTransConfB] <- 0
    adMaybeReleaseWell ()
    let discRelPipeB = not aWellOwned && mRd regPwrCtl = 0x00000001

    // 2d. pwSkl: pre-on PW_2 (WellOwned = false) -> disconnect resets PowerRefs, leaves PW_2 on.
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- 0x0000000D; mmio.[regAudFreqCntrl] <- 0x00004010
    mdAudioService [| adGetPower; -2 |]
    let discPreOn = aPowerRefs = 0 && not aWellOwned && mRd regPwrCtl = 0x0000000D

    // 2e. pwSkl: unreadable regPwrCtl = -1 on disconnect -> resets PowerRefs, keeps WellOwned, 0 writes.
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- 0x00000001; mmio.[regAudFreqCntrl] <- 0x00004010
    mdAudioService [| adGetPower |]
    mmio.[regPwrCtl] <- -1; pwrWrCount <- 0
    mdAudioService [| -2 |]
    let discUnrd = aPowerRefs = 0 && aWellOwned && pwrWrCount = 0

    // 2f. Idle disconnect (PowerRefs=0, WellOwned=false) and adPutPower + pwTgl non-release.
    resetAudio 9 3 450000
    mmio.[regPwrCtl] <- 0x00000001
    mdAudioService [| -2 |]
    let discIdle = aPowerRefs = 0 && not aWellOwned && pwrWrCount = 0
    resetAudio 12 1 652800
    mmio.[regPwrCtl] <- 0x00000005
    mdAudioService [| adGetPower; adGetPower; adPutPower; -2 |]
    let discTgl = aPowerRefs = 0 && not aWellOwned && mRd regPwrCtl = 0x00000035

    let adRequestOk =
        discBefore && discAfter && discHoldSlot && discRelSlot &&
        discHoldPipeB && discRelPipeB && discPreOn && discUnrd && discIdle && discTgl

    // --- 3. Mock-DPCD BIOS 0x721[3] / 0x728 preservation & alreadyDpcd && alreadyOn parity ---
    let auxData = 0x64014
    let auxCtl = 0x64010
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    let mutable failReadAddr = -1
    let mutable write720Count = 0
    let mutable write721Count = 0
    let mutable write722Count = 0
    let mutable write724Count = 0
    let mutable write728Count = 0
    let mutable read728Count = 0
    let mutable auxCtlReg = 0
    let mutable pendingReply = Array.zeroCreate<byte> 20
    let mutable txBuf = Array.zeroCreate<byte> 20
    let noDelay (_: int) = ()
    let dRead r =
        if r = auxCtl then auxCtlReg
        elif r >= auxData && r < auxData + 20 then
            let off = r - auxData
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let dWrite r v =
        if r >= auxData && r < auxData + 20 then
            let off = r - auxData
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = auxCtl then
            if (v &&& 0x80000000) = 0 then
                auxCtlReg <- 0
            else
                let isRd = (int txBuf.[0] &&& 0xF0) = 0x90
                let addr = ((int txBuf.[0] &&& 0x0F) <<< 16) ||| (int txBuf.[1] <<< 8) ||| int txBuf.[2]
                let n = int txBuf.[3] + 1
                for i = 0 to 19 do pendingReply.[i] <- 0uy
                if isRd then
                    if addr = 0x728 then read728Count <- read728Count + 1
                    if addr = failReadAddr then
                        pendingReply.[0] <- 0x10uy
                        auxCtlReg <- 0x40000000 ||| (1 <<< 20)
                    else
                        pendingReply.[0] <- 0uy
                        for i = 0 to n - 1 do
                            pendingReply.[i + 1] <- byte (if dpcd.ContainsKey (addr + i) then dpcd.[addr + i] else 0)
                        auxCtlReg <- 0x40000000 ||| ((n + 1) <<< 20)
                else
                    for i = 0 to n - 1 do
                        dpcd.[addr + i] <- int txBuf.[4 + i]
                    if addr = 0x720 then write720Count <- write720Count + 1
                    elif addr = 0x721 then write721Count <- write721Count + 1
                    elif addr = 0x722 then write722Count <- write722Count + 1
                    elif addr = 0x724 then write724Count <- write724Count + 1
                    elif addr = 0x728 then write728Count <- write728Count + 1
                    pendingReply.[0] <- 0uy
                    auxCtlReg <- 0x40000000 ||| (1 <<< 20)
    let dRead1 addr =
        let struct (ok, b0, _, _, _) = edpAuxDpcdRead4 0 addr 1 dRead dWrite noDelay
        if ok then b0 else -1
    let dWrite1 addr v =
        edpAuxDpcdWrite2 0 addr v 0 1 dRead dWrite noDelay
    let mutable bReady = 0
    let mutable bLsb = 0
    let mutable bEn = 0
    let mutable bFreqCap = 0
    let mutable bVbCap = 0
    let mutable bFreqSet = 0
    let mutable bPwmPn = 0
    let mutable bPct = -1
    let mutable gPct = -1
    let mutable vbtHz = 0
    let resetBlc () =
        dpcd.Clear()
        dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0xE6; dpcd.[0x703] <- 0x00; dpcd.[0x704] <- 0x00
        dpcd.[0x720] <- 0x00; dpcd.[0x721] <- 0x00
        dpcd.[0x722] <- 0x00; dpcd.[0x723] <- 0x00
        dpcd.[0x724] <- 0x0C; dpcd.[0x728] <- 0x05
        failReadAddr <- -1
        write720Count <- 0; write721Count <- 0; write722Count <- 0
        write724Count <- 0; write728Count <- 0; read728Count <- 0
        bReady <- 0; bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0
        bFreqSet <- 0; bPwmPn <- 0; bPct <- -1; gPct <- -1; vbtHz <- 0
    let probeBlc () =
        bReady <- 0; bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0; bFreqSet <- 0; bPwmPn <- 0
        let struct (ok, c1, c2, c3, c4) = edpAuxDpcdRead4 0 edpDpcdGeneralCap1 4 dRead dWrite noDelay
        if not ok then 0
        else
            let struct (auxSet, auxEn, lsb, _) = edpAuxBlcDecodeCaps c1 c2 c3 c4
            let struct (fCap, _, vbCap, _, _, _) = edpAuxBlcDecodeFlags c1 c2
            bFreqCap <- if fCap then 1 else 0
            bVbCap <- if vbCap then 1 else 0
            if not auxSet then 0
            else
                bLsb <- if lsb then 1 else 0
                bEn <- if auxEn then 1 else 0
                bReady <- 1
                1
    let preserveBiosFreq c721 =
        if c721 < 0 || (c721 &&& edpBlcFreqAuxSetEn) = 0 then false
        else
            let rawF = dRead1 edpDpcdBacklightFreqSet
            if rawF < 0 then true
            elif edpAuxBlcHasValidBiosFreq c721 rawF then
                bFreqSet <- edpAuxBlcDecodeFreqSet rawF
                let rawPn = dRead1 edpDpcdPwmgenBitCount
                if rawPn >= 0 then
                    let pn = rawPn &&& edpPwmgenBitCountMask
                    if pn <= 16 then bPwmPn <- pn
                true
            else false
    let readPct () =
        let lsb = bLsb = 1
        let nB = if lsb then 2 else 1
        let struct (ok, msb, lo, _, _) = edpAuxDpcdRead4 0 edpDpcdBacklightBrightnessMsb nB dRead dWrite noDelay
        if not ok then -1 else edpAuxBlcPctFromLevel (edpAuxBlcDecodeBrightness msb lo lsb) lsb
    let setPct pct =
        let lsb = bLsb = 1
        let lv = edpAuxBlcLevelFromPct pct lsb
        let struct (msb, lo, nB) = edpAuxBlcEncodeBrightness lv lsb
        if edpAuxDpcdWrite2 0 edpDpcdBacklightBrightnessMsb msb lo nB dRead dWrite noDelay then
            bPct <- pct; gPct <- pct; 1
        else 0
    let enableEx freqAuxEn vblankSync =
        let wantFreq = freqAuxEn && bFreqCap = 1
        let wantVb = vblankSync && bVbCap = 1
        let curMode = dRead1 edpDpcdBacklightModeSet
        let nextMode = edpAuxBlcModeValEx curMode true wantFreq false
        if nextMode < 0 || (nextMode <> (curMode &&& 0xFF) && not (dWrite1 edpDpcdBacklightModeSet nextMode)) then 0
        elif bEn = 0 then 1
        else
            let curCtl = dRead1 edpDpcdDisplayControl
            let nextCtl = edpAuxBlcDisplayCtlValEx curCtl true wantVb
            if nextCtl < 0 || (nextCtl <> (curCtl &&& 0xFF) && not (dWrite1 edpDpcdDisplayControl nextCtl)) then 0
            else 1
    // Parity runner modeling both gpu_intel.fs intelAuxBlcInit and intel_dp.fs mdEdpAuxBlcOnEx.
    let runBlcInit useVb =
        if probeBlc () = 1 then
            let curMode = dRead1 edpDpcdBacklightModeSet
            let curCtl = if bEn = 1 then dRead1 edpDpcdDisplayControl else edpBlcEnable
            let alreadyDpcd = curMode >= 0 && (curMode &&& edpBlcModeMask) = edpBlcModeDpcd
            let alreadyOn = curCtl >= 0 && (bEn = 0 || (curCtl &&& edpBlcEnable) <> 0)
            let wantVb = useVb && bVbCap = 1
            if alreadyDpcd && alreadyOn then
                let freqKeep =
                    if bFreqCap = 1 && vbtHz = 0 then preserveBiosFreq curMode
                    else (curMode &&& edpBlcFreqAuxSetEn) <> 0
                let pct = readPct ()
                if pct >= 0 then
                    bPct <- pct; gPct <- pct; 1
                elif setPct 100 = 1 then
                    if bFreqCap = 1 && vbtHz = 0 then enableEx freqKeep wantVb else 1
                else 0
            else
                let freqOk =
                    if bFreqCap = 1 && vbtHz = 0 && curMode >= 0 then preserveBiosFreq curMode
                    else false
                if setPct 100 = 1 then enableEx freqOk wantVb else 0
        else 0

    // 3a. vbtHz=0 + 0x721[3]=1 + valid 0x728=0x05 + 0x724=0x0C (cold bring-up) -> preserves 0x721[3] & records freq/pn.
    resetBlc(); dpcd.[0x721] <- 0x08
    let bPreserveOk =
        runBlcInit false = 1 &&
        dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x01 &&
        dpcd.[0x722] = 0xFF && dpcd.[0x723] = 0xFF &&
        bFreqSet = 5 && bPwmPn = 12 && bPct = 100 && gPct = 100 &&
        write724Count = 0 && write728Count = 0

    // 3b. vbtHz=0 + 0x721[3]=1 + valid 0x728=0x05 + 0x724 read error -> preserves 0x721[3], records freqSet=5, pwmPn=0.
    resetBlc(); dpcd.[0x721] <- 0x08; failReadAddr <- edpDpcdPwmgenBitCount
    let bPnErrOk =
        runBlcInit false = 1 && dpcd.[0x721] = 0x0A && bFreqSet = 5 && bPwmPn = 0 &&
        write724Count = 0 && write728Count = 0

    // 3c. vbtHz=0 + 0x721[3]=1 + stale 0x728=0x00 -> clears 0x721[3] to 0x02.
    resetBlc(); dpcd.[0x721] <- 0x08; dpcd.[0x728] <- 0x00
    let bStaleClrOk =
        runBlcInit false = 1 && dpcd.[0x721] = 0x02 && bFreqSet = 0 && bPwmPn = 0 &&
        write724Count = 0 && write728Count = 0

    // 3d. vbtHz=0 + 0x721[3]=1 + unreadable 0x728 -> does NOT clobber 0x721[3].
    resetBlc(); dpcd.[0x721] <- 0x08; failReadAddr <- edpDpcdBacklightFreqSet
    let bFreqUnrdOk =
        runBlcInit false = 1 && dpcd.[0x721] = 0x0A && bFreqSet = 0 && bPwmPn = 0 &&
        write724Count = 0 && write728Count = 0

    // 3e. alreadyDpcd && alreadyOn with readable brightness (50%, 0x8000) -> keeps brightness, zero writes, records BIOS freq.
    resetBlc(); dpcd.[0x721] <- 0x0A; dpcd.[0x720] <- 0x01; dpcd.[0x722] <- 0x80; dpcd.[0x723] <- 0x00
    let bKeepOk =
        runBlcInit false = 1 &&
        bPct = 50 && gPct = 50 && bFreqSet = 5 && bPwmPn = 12 &&
        dpcd.[0x722] = 0x80 && dpcd.[0x723] = 0x00 &&
        write720Count = 0 && write721Count = 0 && write722Count = 0 &&
        write724Count = 0 && write728Count = 0

    // 3f. alreadyDpcd && alreadyOn with unreadable brightness -> restores 100%, preserves valid BIOS freq; clears stale 0x728=0.
    resetBlc(); dpcd.[0x721] <- 0x0A; dpcd.[0x720] <- 0x01; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let bRestoreKeepOk =
        runBlcInit false = 1 &&
        bPct = 100 && gPct = 100 && bFreqSet = 5 && bPwmPn = 12 &&
        dpcd.[0x721] = 0x0A && dpcd.[0x722] = 0xFF && dpcd.[0x723] = 0xFF &&
        write724Count = 0 && write728Count = 0
    resetBlc(); dpcd.[0x721] <- 0x0A; dpcd.[0x720] <- 0x01; dpcd.[0x728] <- 0x00; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let bRestoreClrStaleOk =
        runBlcInit false = 1 &&
        bPct = 100 && gPct = 100 && bFreqSet = 0 && bPwmPn = 0 &&
        dpcd.[0x721] = 0x02 && dpcd.[0x722] = 0xFF && dpcd.[0x723] = 0xFF &&
        write724Count = 0 && write728Count = 0

    // 3g. alreadyDpcd && alreadyOn with auxEn=0 (0x701[2]=0) keeps brightness and records BIOS freq.
    resetBlc(); dpcd.[0x701] <- 0x01; dpcd.[0x721] <- 0x0A; dpcd.[0x720] <- 0x00; dpcd.[0x722] <- 0x40; dpcd.[0x723] <- 0x00
    let bNoAuxEnKeepOk =
        runBlcInit false = 1 && bEn = 0 && bPct = 25 && gPct = 25 && bFreqSet = 5 && bPwmPn = 12 &&
        write722Count = 0 && write720Count = 0

    // 3h. freqAuxCap=0 skips reading 0x728 entirely.
    resetBlc(); dpcd.[0x702] <- 0xC6; dpcd.[0x721] <- 0x08
    let bNoFreqCapOk =
        runBlcInit false = 1 && bFreqCap = 0 && read728Count = 0 && bFreqSet = 0 && bPwmPn = 0

    // 3i. alreadyDpcd && !alreadyOn takes bring-up path (lights 100%, preserves BIOS freq).
    resetBlc(); dpcd.[0x721] <- 0x0A; dpcd.[0x720] <- 0x00; dpcd.[0x722] <- 0x40; dpcd.[0x723] <- 0x00
    let bOffBringupOk =
        runBlcInit true = 1 && bPct = 100 && gPct = 100 && bFreqSet = 5 && bPwmPn = 12 &&
        dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x81 && dpcd.[0x722] = 0xFF

    let blcParityOk =
        bPreserveOk && bPnErrOk && bStaleClrOk && bFreqUnrdOk &&
        bKeepOk && bRestoreKeepOk && bRestoreClrStaleOk &&
        bNoAuxEnKeepOk && bNoFreqCapOk && bOffBringupOk

    pureOk && adInitOnceOk && adRequestOk && blcParityOk

// Wave 17:
//  1. Pure edpAuxBlcBiosFreqAction assertions (0=clear, 1=keep unreadable, 2=keep+record).
//  2. Mock-MMIO adOnCdclkChange + mdEnsureCdclkAudio hook on displayVer >= 13:
//     uninitialized guard, runtime CDCLK transitions (172.8->652.8->307.2 MHz),
//     <400 / 0 / -1 safety, displayVer < 13 gating, and unchanged/failed CDCLK skip.
//  3. Mock-DPCD parity across intelAuxBlcInit and mdEdpAuxBlcOnEx for
//     alreadyDpcd && alreadyOn: pct < 0 with vbtBlcHz > 0 (re-apply / out-of-range),
//     vbtBlcHz = 0 (BIOS preserve/unreadable/stale), freqAuxCap = 0, and opt-in
//     vblankSync (honored on bring-up and pct < 0 restore; zero writes when pct >= 0).
let checkGen9Wave17 () =
    // --- 1. Pure edpAuxBlcBiosFreqAction assertions ---
    let pureOk =
        edpAuxBlcBiosFreqAction 0x0A 0x05 = 2 &&
        edpAuxBlcBiosFreqAction 0x08 0x01 = 2 &&
        edpAuxBlcBiosFreqAction 0x08 0xFF = 2 &&
        edpAuxBlcBiosFreqAction 0x0A -1 = 1 &&
        edpAuxBlcBiosFreqAction 0x08 0x00 = 0 &&
        edpAuxBlcBiosFreqAction 0x02 0x05 = 0 &&
        edpAuxBlcBiosFreqAction -1 0x05 = 0

    // --- 2. Mock-MMIO adOnCdclkChange + mdEnsureCdclkAudio ---
    let regAudTsCdclkM = 0x65EA0
    let regAudTsCdclkN = 0x65EA4
    let regAudFreqCntrl = 0x65900
    let regPwrCtl = 0x45404
    let tsMVal = 60 ||| (1 <<< 31)
    let mmio = System.Collections.Generic.Dictionary<int, int>()
    let mutable curVer = 13
    let mutable curWells = 2
    let mutable curCdclk = 0
    let mutable aInit = false
    let mutable aFreqCntrl = -1
    let mutable tsMWr = 0
    let mutable tsNWr = 0
    let mRd r = if mmio.ContainsKey r then mmio.[r] else 0
    let mWr r v =
        if r = regAudTsCdclkM then tsMWr <- tsMWr + 1
        elif r = regAudTsCdclkN then tsNWr <- tsNWr + 1
        mmio.[r] <- v
    let adOnCdclkChange newCdclk =
        if aInit && curVer >= 13 then
            let tsN = audioTsCdclkN newCdclk
            if tsN > 0 then
                mWr regAudTsCdclkN tsN
                mWr regAudTsCdclkM tsMVal
    let adInitOnce () =
        if not aInit then
            let pwrCtl = if curVer >= 12 then 0 else mRd regPwrCtl
            if audioFreqCntrlShouldCapture curVer pwrCtl curWells then
                aInit <- true
                let saved = if curVer >= 12 then audFreqGen12Val else mRd regAudFreqCntrl
                aFreqCntrl <- audioFreqCntrlVal curVer saved
                adOnCdclkChange curCdclk
    let mdEnsureCdclkAudio targetCdclk failSet =
        let prev = curCdclk
        if not failSet && targetCdclk <> curCdclk then
            curCdclk <- targetCdclk
        if curCdclk <> prev then adOnCdclkChange curCdclk
    let resetAud ver wells cdclk =
        curVer <- ver; curWells <- wells; curCdclk <- cdclk
        aInit <- false; aFreqCntrl <- -1; tsMWr <- 0; tsNWr <- 0
        mmio.Clear()
        mmio.[regPwrCtl] <- 0x0000000D
        mmio.[regAudFreqCntrl] <- 0x00004010

    // 2a. Uninitialized audio ignores adOnCdclkChange.
    resetAud 13 2 172800
    adOnCdclkChange 652800
    let uninitSkip = not aInit && tsNWr = 0 && tsMWr = 0

    // 2b. Runtime CDCLK transitions on displayVer 13 (172.8 -> 652.8 -> 307.2 MHz).
    adInitOnce ()
    let init172 = aInit && tsNWr = 1 && tsMWr = 1 && mRd regAudTsCdclkN = 432 && mRd regAudTsCdclkM = tsMVal
    mdEnsureCdclkAudio 652800 false
    let step652 = tsNWr = 2 && tsMWr = 2 && mRd regAudTsCdclkN = 1632 && mRd regAudTsCdclkM = tsMVal
    mdEnsureCdclkAudio 307200 false
    let step307 = tsNWr = 3 && tsMWr = 3 && mRd regAudTsCdclkN = 768 && mRd regAudTsCdclkM = tsMVal

    // 2c. Safe no-op on unchanged CDCLK and failed mdSetCdclk.
    mdEnsureCdclkAudio 307200 false
    mdEnsureCdclkAudio 652800 true
    let noopSameFail = tsNWr = 3 && tsMWr = 3 && curCdclk = 307200 && mRd regAudTsCdclkN = 768

    // 2d. Safe no-op on invalid/too-small CDCLK (0, 399, 300, -1).
    adOnCdclkChange 0
    adOnCdclkChange 399
    adOnCdclkChange 300
    adOnCdclkChange -1
    let invalidSkip = tsNWr = 3 && tsMWr = 3 && mRd regAudTsCdclkN = 768

    // 2e. displayVer 12 and 9 skip TS_CDCLK updates even when initialized.
    resetAud 12 1 172800
    adInitOnce ()
    mdEnsureCdclkAudio 652800 false
    let ver12Skip = aInit && tsNWr = 0 && tsMWr = 0
    resetAud 9 3 337500
    adInitOnce ()
    mdEnsureCdclkAudio 450000 false
    let ver9Skip = aInit && tsNWr = 0 && tsMWr = 0

    let cdclkHookOk = uninitSkip && init172 && step652 && step307 && noopSameFail && invalidSkip && ver12Skip && ver9Skip

    // --- 3. Mock-DPCD parity: alreadyDpcd && alreadyOn, pct < 0, vbtBlcHz > 0, opt-in vblankSync ---
    let auxData = 0x64014
    let auxCtl = 0x64010
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    let mutable failReadAddr = -1
    let mutable wr720 = 0
    let mutable wr721 = 0
    let mutable wr722 = 0
    let mutable wr724 = 0
    let mutable wr728 = 0
    let mutable auxCtlReg = 0
    let mutable pendingReply = Array.zeroCreate<byte> 20
    let mutable txBuf = Array.zeroCreate<byte> 20
    let noDelay (_: int) = ()
    let dRead r =
        if r = auxCtl then auxCtlReg
        elif r >= auxData && r < auxData + 20 then
            let off = r - auxData
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let dWrite r v =
        if r >= auxData && r < auxData + 20 then
            let off = r - auxData
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = auxCtl then
            if (v &&& 0x80000000) = 0 then auxCtlReg <- 0
            else
                let isRd = (int txBuf.[0] &&& 0xF0) = 0x90
                let addr = ((int txBuf.[0] &&& 0x0F) <<< 16) ||| (int txBuf.[1] <<< 8) ||| int txBuf.[2]
                let n = int txBuf.[3] + 1
                for i = 0 to 19 do pendingReply.[i] <- 0uy
                if isRd then
                    if addr = failReadAddr then
                        pendingReply.[0] <- 0x10uy
                        auxCtlReg <- 0x40000000 ||| (1 <<< 20)
                    else
                        pendingReply.[0] <- 0uy
                        for i = 0 to n - 1 do
                            pendingReply.[i + 1] <- byte (if dpcd.ContainsKey (addr + i) then dpcd.[addr + i] else 0)
                        auxCtlReg <- 0x40000000 ||| ((n + 1) <<< 20)
                else
                    for i = 0 to n - 1 do dpcd.[addr + i] <- int txBuf.[4 + i]
                    if addr = 0x720 then wr720 <- wr720 + 1
                    elif addr = 0x721 then wr721 <- wr721 + 1
                    elif addr = 0x722 then wr722 <- wr722 + 1
                    elif addr = 0x724 then wr724 <- wr724 + 1
                    elif addr = 0x728 then wr728 <- wr728 + 1
                    pendingReply.[0] <- 0uy
                    auxCtlReg <- 0x40000000 ||| (1 <<< 20)
    let dRead1 addr =
        let struct (ok, b0, _, _, _) = edpAuxDpcdRead4 0 addr 1 dRead dWrite noDelay
        if ok then b0 else -1
    let dWrite1 addr v =
        edpAuxDpcdWrite2 0 addr v 0 1 dRead dWrite noDelay
    let mutable bLsb = 0
    let mutable bEn = 0
    let mutable bFreqCap = 0
    let mutable bVbCap = 0
    let mutable bFreqSet = 0
    let mutable bPwmPn = 0
    let mutable bPct = -1
    let mutable gPct = -1
    let mutable vbtHz = 0
    let resetBlc () =
        dpcd.Clear()
        dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0xE6; dpcd.[0x703] <- 0x00; dpcd.[0x704] <- 0x00
        dpcd.[0x720] <- 0x01; dpcd.[0x721] <- 0x0A
        dpcd.[0x722] <- 0x80; dpcd.[0x723] <- 0x00
        dpcd.[0x724] <- 0x0C; dpcd.[0x725] <- 0x08; dpcd.[0x726] <- 0x10; dpcd.[0x728] <- 0x05
        dpcd.[0x72A] <- 0x00; dpcd.[0x72B] <- 0x00; dpcd.[0x72C] <- 0x00
        dpcd.[0x72D] <- 0x00; dpcd.[0x72E] <- 0x00; dpcd.[0x72F] <- 0x00
        failReadAddr <- -1
        wr720 <- 0; wr721 <- 0; wr722 <- 0; wr724 <- 0; wr728 <- 0
        bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0
        bFreqSet <- 0; bPwmPn <- 0; bPct <- -1; gPct <- -1; vbtHz <- 0
    let probeBlc () =
        bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0; bFreqSet <- 0; bPwmPn <- 0
        let struct (ok, c1, c2, c3, c4) = edpAuxDpcdRead4 0 edpDpcdGeneralCap1 4 dRead dWrite noDelay
        if not ok then 0
        else
            let struct (auxSet, auxEn, lsb, _) = edpAuxBlcDecodeCaps c1 c2 c3 c4
            let struct (fCap, _, vbCap, _, _, _) = edpAuxBlcDecodeFlags c1 c2
            bFreqCap <- if fCap then 1 else 0
            bVbCap <- if vbCap then 1 else 0
            if not auxSet then 0
            else bLsb <- (if lsb then 1 else 0); bEn <- (if auxEn then 1 else 0); 1
    let preserveBiosFreq c721 =
        if c721 < 0 || (c721 &&& edpBlcFreqAuxSetEn) = 0 then false
        else
            let rawF = dRead1 edpDpcdBacklightFreqSet
            let act = edpAuxBlcBiosFreqAction c721 rawF
            if act = 2 then
                bFreqSet <- edpAuxBlcDecodeFreqSet rawF
                let rawPn = dRead1 edpDpcdPwmgenBitCount
                if rawPn >= 0 then
                    let pn = rawPn &&& edpPwmgenBitCountMask
                    if pn <= 16 then bPwmPn <- pn
                true
            elif act = 1 then true
            else false
    let setFreqHz targetHz =
        let struct (okPn, rMin, rMax, _, _) = edpAuxDpcdRead4 0 edpDpcdPwmgenBitCountCapMin 2 dRead dWrite noDelay
        let struct (pnOk, pnMin, pnMax) = if okPn then edpAuxBlcDecodePwmgenRange rMin rMax else struct (false, 0, 0)
        if not pnOk then false
        else
            let struct (okLo, l0, l1, l2, _) = edpAuxDpcdRead4 0 edpDpcdBacklightFreqCapMinMsb 3 dRead dWrite noDelay
            let struct (okHi, h0, h1, h2, _) = edpAuxDpcdRead4 0 edpDpcdBacklightFreqCapMaxMsb 3 dRead dWrite noDelay
            let capMin = if okLo then edpAuxBlcDecodeFreqCap l0 l1 l2 else -1
            let capMax = if okHi then edpAuxBlcDecodeFreqCap h0 h1 h2 else -1
            if capMin < 0 || capMax < 0 then false
            else
                let struct (fitOk, pn, f) = edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMin capMax
                let encF = if fitOk then edpAuxBlcEncodeFreqSet f else -1
                if encF < 0 then false
                elif not (dWrite1 edpDpcdPwmgenBitCount (pn &&& edpPwmgenBitCountMask)) then false
                elif not (dWrite1 edpDpcdBacklightFreqSet encF) then false
                else bFreqSet <- encF; bPwmPn <- pn; true
    let readPct () =
        let lsb = bLsb = 1
        let nB = if lsb then 2 else 1
        let struct (ok, msb, lo, _, _) = edpAuxDpcdRead4 0 edpDpcdBacklightBrightnessMsb nB dRead dWrite noDelay
        if not ok then -1 else edpAuxBlcPctFromLevel (edpAuxBlcDecodeBrightness msb lo lsb) lsb
    let setPct pct =
        let lsb = bLsb = 1
        let lv = edpAuxBlcLevelFromPct pct lsb
        let struct (msb, lo, nB) = edpAuxBlcEncodeBrightness lv lsb
        if edpAuxDpcdWrite2 0 edpDpcdBacklightBrightnessMsb msb lo nB dRead dWrite noDelay then
            bPct <- pct; gPct <- pct; 1
        else 0
    // Mirrors both intelAuxBlcInit (useEx = false) and mdEdpAuxBlcOnEx (useEx = true).
    let runBlc useEx vblankSync =
        if probeBlc () = 1 then
            let curMode = dRead1 edpDpcdBacklightModeSet
            let curCtl = if bEn = 1 then dRead1 edpDpcdDisplayControl else edpBlcEnable
            let alreadyDpcd = curMode >= 0 && (curMode &&& edpBlcModeMask) = edpBlcModeDpcd
            let alreadyOn = curCtl >= 0 && (bEn = 0 || (curCtl &&& edpBlcEnable) <> 0)
            let wantVb = vblankSync && bVbCap = 1
            let pct = if alreadyDpcd && alreadyOn then readPct () else -1
            if alreadyDpcd && alreadyOn && pct >= 0 then
                if bFreqCap = 1 && vbtHz = 0 then
                    let _ = preserveBiosFreq curMode
                    ()
                bPct <- pct; gPct <- pct; 1
            else
                let freqOk =
                    if bFreqCap = 1 && vbtHz > 0 then setFreqHz vbtHz
                    elif bFreqCap = 1 && curMode >= 0 then preserveBiosFreq curMode
                    else false
                if setPct 100 = 1 then
                    if useEx then
                        let m = dRead1 edpDpcdBacklightModeSet
                        let nm = edpAuxBlcModeValEx m true (freqOk && bFreqCap = 1) false
                        let mOk = nm >= 0 && (nm = (m &&& 0xFF) || dWrite1 edpDpcdBacklightModeSet nm)
                        if not mOk then 0
                        elif bEn = 0 then 1
                        else
                            let c = dRead1 edpDpcdDisplayControl
                            let nc = edpAuxBlcDisplayCtlValEx c true wantVb
                            if nc >= 0 && (nc = (c &&& 0xFF) || dWrite1 edpDpcdDisplayControl nc) then 1 else 0
                    else
                        let m = dRead1 edpDpcdBacklightModeSet
                        let nm = if bFreqCap = 1 then edpAuxBlcModeValEx m true freqOk false else edpAuxBlcModeVal m true
                        let mOk = nm >= 0 && (nm = (m &&& 0xFF) || dWrite1 edpDpcdBacklightModeSet nm)
                        if not mOk then 0
                        elif bEn = 0 then 1
                        else
                            let c = dRead1 edpDpcdDisplayControl
                            let nc = edpAuxBlcDisplayCtlVal c true
                            if nc >= 0 && (nc = (c &&& 0xFF) || dWrite1 edpDpcdDisplayControl nc) then 1 else 0
                else 0
        else 0

    // 3a. alreadyDpcd && alreadyOn, pct < 0, vbtHz = 200 (27MHz / (2 * 2^16) = 206 Hz):
    //     both intelAuxBlcInit & mdEdpAuxBlcOnEx re-apply vbtHz (pn=16, f=2), restore 100%, set 0x721[3].
    resetBlc(); vbtHz <- 200; dpcd.[0x721] <- 0x02; dpcd.[0x728] <- 0x05; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let r3aGpu = runBlc false false
    let ok3aGpu =
        r3aGpu = 1 && bPct = 100 && gPct = 100 && bPwmPn = 16 && bFreqSet = 2 &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2 && dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x01 &&
        wr724 = 1 && wr728 = 1
    resetBlc(); vbtHz <- 200; dpcd.[0x721] <- 0x02; dpcd.[0x728] <- 0x05; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let r3aDpVb = runBlc true true
    let ok3aDpVb =
        r3aDpVb = 1 && bPct = 100 && gPct = 100 && bPwmPn = 16 && bFreqSet = 2 &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2 && dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x81 &&
        wr724 = 1 && wr728 = 1

    // 3b. Opt-in vblankSync gated by 0x702[7]: cap=0 keeps 0x720[7] clear; vblankSync=false clears stale 0x720[7].
    resetBlc(); vbtHz <- 200; dpcd.[0x702] <- 0x66; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let ok3bNoCap =
        runBlc true true = 1 && bVbCap = 0 && dpcd.[0x720] = 0x01 && dpcd.[0x724] = 16 && dpcd.[0x728] = 2
    resetBlc(); vbtHz <- 200; dpcd.[0x720] <- 0x81; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let ok3bClrVb =
        runBlc true false = 1 && dpcd.[0x720] = 0x01 && dpcd.[0x724] = 16 && dpcd.[0x728] = 2

    // 3c. alreadyDpcd && alreadyOn, pct < 0, vbtHz out of range -> clears stale 0x721[3], still restores 100% + honors vblankSync.
    resetBlc(); vbtHz <- 50000000; dpcd.[0x721] <- 0x0A; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let ok3cGpu =
        runBlc false false = 1 && bPct = 100 && dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x01 && wr724 = 0 && wr728 = 0
    resetBlc(); vbtHz <- 50000000; dpcd.[0x721] <- 0x0A; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let ok3cDp =
        runBlc true true = 1 && bPct = 100 && dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x81 && wr724 = 0 && wr728 = 0

    // 3d. alreadyDpcd && alreadyOn, pct < 0, freqAuxCap = 0 -> mdEdpAuxBlcOnEx clears stale 0x721[3] AND honors vblankSync.
    resetBlc(); dpcd.[0x702] <- 0xC6; dpcd.[0x721] <- 0x0A; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let ok3dNoFreqCapVb =
        runBlc true true = 1 && bFreqCap = 0 && bVbCap = 1 && dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x81 &&
        wr724 = 0 && wr728 = 0

    // 3e. alreadyDpcd && alreadyOn, pct >= 0 (50%) with vblankSync=true -> zero DPCD writes (keeps firmware 0x720).
    resetBlc(); dpcd.[0x720] <- 0x01; dpcd.[0x721] <- 0x0A; dpcd.[0x722] <- 0x80; dpcd.[0x723] <- 0x00
    let ok3eKeepZeroWr =
        runBlc true true = 1 && bPct = 50 && gPct = 50 && bFreqSet = 5 && bPwmPn = 12 &&
        dpcd.[0x720] = 0x01 && wr720 = 0 && wr721 = 0 && wr722 = 0 && wr724 = 0 && wr728 = 0

    // 3f. alreadyDpcd && alreadyOn, pct < 0, vbtHz = 0 -> preserves valid BIOS freq & honors vblankSync; clears stale 0x728=0.
    resetBlc(); dpcd.[0x721] <- 0x0A; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let ok3fPreserveVb =
        runBlc true true = 1 && bFreqSet = 5 && bPwmPn = 12 && dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x81 &&
        wr724 = 0 && wr728 = 0
    resetBlc(); dpcd.[0x721] <- 0x0A; dpcd.[0x728] <- 0x00; failReadAddr <- edpDpcdBacklightBrightnessMsb
    let ok3fStaleVb =
        runBlc true true = 1 && bFreqSet = 0 && bPwmPn = 0 && dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x81 &&
        wr724 = 0 && wr728 = 0

    let blcW17Ok =
        ok3aGpu && ok3aDpVb && ok3bNoCap && ok3bClrVb &&
        ok3cGpu && ok3cDp && ok3dNoFreqCapVb && ok3eKeepZeroWr &&
        ok3fPreserveVb && ok3fStaleVb

    pureOk && cdclkHookOk && blcW17Ok

// Wave 18:
//  1. Mock-MMIO mdEnableMode / mdEnableDp DP fallback retry calling
//     mdEnsureCdclkAudio when a fallback crosses the CDCLK/voltage threshold
//     (> 594000 kHz -> volt 2), including no-op below threshold, failed
//     mdSetCdclk, retrain skipping failed (startRate, startLanes), and
//     displayVer 12 skipping AUD_TS_CDCLK_M/N.
//  2. Mock-MMIO adOnCdclkChange power-well guard on displayVer >= 13
//     (pwXelpd = 2): skips writes when PW_2 state bit is down, request-only,
//     or regPwrCtl = -1; writes exact AUD_TS_CDCLK_M/N when PW_2 is up.
//  3. Mock-DPCD parity for factored mdEdpAuxBlcApplyFreq and intelAuxBlcInitEx
//     opt-in vblankSync parity with mdEdpAuxBlcOnEx (including freqAuxCap = 0
//     clearing stale 0x721[3] and honoring vblankSync).
let checkGen9Wave18 () =
    // --- 1 & 2. Mock-MMIO mdEnableMode DP fallback + adOnCdclkChange power-well guard ---
    let regAudTsCdclkM = 0x65EA0
    let regAudTsCdclkN = 0x65EA4
    let regPwrCtl = 0x45404
    let tsMVal = 60 ||| (1 <<< 31)
    let mdRates = [| 162000; 216000; 243000; 270000; 324000; 432000; 540000; 810000 |]
    let mdFits clk rate lanes = clk * 3 <= rate * lanes
    let mmio = System.Collections.Generic.Dictionary<int, int>()
    let mutable curVer = 13
    let mutable curWells = 2
    let mutable curCdclk = 307200
    let mutable curVolt = 0
    let mutable aInit = true
    let mutable setCdclkCalls = 0
    let mutable lastSetVolt = -1
    let mutable failSetCdclk = false
    let mutable tsMWr = 0
    let mutable tsNWr = 0
    let mutable moRate = 0
    let mutable moLanes = 0
    let mutable moTrainFails = 0
    let mutable succeedRate = 0
    let mutable succeedLanes = 0
    let mRd r = if mmio.ContainsKey r then mmio.[r] else 0
    let mWr r v =
        if r = regAudTsCdclkM then tsMWr <- tsMWr + 1
        elif r = regAudTsCdclkN then tsNWr <- tsNWr + 1
        mmio.[r] <- v
    let adOnCdclkChange newCdclk =
        if aInit && curVer >= 13 then
            let tsN = audioTsCdclkN newCdclk
            if tsN > 0 && audioWellIsOn (mRd regPwrCtl) curWells then
                mWr regAudTsCdclkN tsN
                mWr regAudTsCdclkM tsMVal
    let mdSetCdclk want volt =
        setCdclkCalls <- setCdclkCalls + 1
        lastSetVolt <- volt
        if not failSetCdclk then
            curCdclk <- want
            curVolt <- volt
    let mdEnsureCdclk clk portClk =
        let baseWant = if clk > 614400 then 652800 elif clk > 345600 then 307200 else 172800
        let volt = if portClk > 594000 then 2 else 0
        // Crossing into voltage level 2 bumps CDCLK on this mock platform table.
        let want = if volt >= 2 && curCdclk < 652800 then 652800 else max curCdclk baseWant
        if want <> curCdclk || volt > curVolt then mdSetCdclk want volt
    let mdEnsureCdclkAudio clk portClk =
        let prev = curCdclk
        mdEnsureCdclk clk portClk
        if curCdclk <> prev then adOnCdclkChange curCdclk
    let mdPickSstLinkAfter clk maxRate maxLanes rate lanes =
        let mutable found = 0
        let mutable i = 0
        while found = 0 && i < mdRates.Length && mdRates.[i] <= maxRate do
            let r = mdRates.[i]
            if r >= rate then
                let mutable l = if r = rate then lanes * 2 else 1
                while found = 0 && l <= maxLanes do
                    if mdFits clk r l then
                        moRate <- r
                        moLanes <- l
                        found <- 1
                    l <- l * 2
            i <- i + 1
        found
    let mdEnableMode clk initRate initLanes maxRate maxLanes retrain =
        moRate <- initRate
        moLanes <- initLanes
        let prevCdclk = curCdclk
        mdEnsureCdclk clk moRate
        if curCdclk <> prevCdclk then adOnCdclkChange curCdclk
        let startRate = moRate
        let startLanes = moLanes
        let mutable first = retrain
        let mutable ok = 0
        let mutable more = 1
        while ok = 0 && more = 1 do
            if moRate = succeedRate && moLanes = succeedLanes then
                ok <- 1
            else
                moTrainFails <- moTrainFails + 1
                if first then
                    first <- false
                    more <- mdPickSstLinkAfter clk maxRate maxLanes 0 0
                else
                    more <- mdPickSstLinkAfter clk maxRate maxLanes moRate moLanes
                if more = 1 && retrain && moRate = startRate && moLanes = startLanes then
                    more <- mdPickSstLinkAfter clk maxRate maxLanes moRate moLanes
                if more = 1 then mdEnsureCdclkAudio clk moRate
        ok
    let resetMode ver wells cdclk volt pwrCtl =
        curVer <- ver; curWells <- wells; curCdclk <- cdclk; curVolt <- volt
        aInit <- true; setCdclkCalls <- 0; lastSetVolt <- -1; failSetCdclk <- false
        tsMWr <- 0; tsNWr <- 0; moTrainFails <- 0
        mmio.Clear()
        mmio.[regPwrCtl] <- pwrCtl

    // 1a. displayVer 13, PW_2 up: fallback 540000x2 -> 540000x4 -> 810000x1 crosses 594 MHz ->
    //     calls mdEnsureCdclkAudio -> raises volt 0->2, CDCLK 307200->652800, writes AUD_TS_CDCLK_M/N.
    resetMode 13 2 307200 0 0x0000000D
    succeedRate <- 810000; succeedLanes <- 1
    let r1a = mdEnableMode 180000 540000 2 810000 4 false
    let ok1a =
        r1a = 1 && moRate = 810000 && moLanes = 1 && moTrainFails >= 2 &&
        setCdclkCalls = 1 && lastSetVolt = 2 && curVolt = 2 && curCdclk = 652800 &&
        tsNWr = 1 && tsMWr = 1 && mRd regAudTsCdclkN = 1632 && mRd regAudTsCdclkM = tsMVal

    // 1b. Fallback staying <= 594000 kHz with unchanged CDCLK does not call mdSetCdclk or adOnCdclkChange.
    resetMode 13 2 307200 0 0x0000000D
    succeedRate <- 540000; succeedLanes <- 2
    let r1b = mdEnableMode 180000 270000 2 810000 4 false
    let ok1b =
        r1b = 1 && moRate = 540000 && moLanes = 2 &&
        setCdclkCalls = 0 && curVolt = 0 && curCdclk = 307200 && tsNWr = 0 && tsMWr = 0

    // 1c. Failed mdSetCdclk during fallback crossing threshold skips adOnCdclkChange.
    resetMode 13 2 307200 0 0x0000000D
    failSetCdclk <- true
    succeedRate <- 810000; succeedLanes <- 1
    let r1c = mdEnableMode 180000 540000 4 810000 4 false
    let ok1c =
        r1c = 1 && moRate = 810000 && moLanes = 1 &&
        setCdclkCalls >= 1 && curVolt = 0 && curCdclk = 307200 && tsNWr = 0 && tsMWr = 0

    // 1d. retrain = true skips already-failed (startRate, startLanes) and crosses threshold on retry.
    resetMode 13 2 307200 0 0x0000000D
    succeedRate <- 810000; succeedLanes <- 2
    let r1d = mdEnableMode 180000 810000 1 810000 4 true
    let ok1d =
        r1d = 1 && moRate = 810000 && moLanes = 2 &&
        curVolt = 2 && curCdclk = 652800 && tsNWr = 1 && tsMWr = 1 &&
        mRd regAudTsCdclkN = 1632 && mRd regAudTsCdclkM = tsMVal

    // 1e. displayVer 12 crossing threshold updates CDCLK/volt but never writes AUD_TS_CDCLK_M/N.
    resetMode 12 1 307200 0 0x00000035
    succeedRate <- 810000; succeedLanes <- 1
    let r1e = mdEnableMode 180000 540000 4 810000 4 false
    let ok1e =
        r1e = 1 && curVolt = 2 && curCdclk = 652800 && tsNWr = 0 && tsMWr = 0

    // 2a-2c. displayVer 13 adOnCdclkChange skips writes when PW_2 state bit is down,
    //        request-only, or regPwrCtl is unreadable (-1), including during DP fallback.
    resetMode 13 2 307200 0 0x00000001
    adOnCdclkChange 652800
    let ok2aDirect = tsNWr = 0 && tsMWr = 0
    succeedRate <- 810000; succeedLanes <- 1
    let r2aFb = mdEnableMode 180000 540000 4 810000 4 false
    let ok2aFb = r2aFb = 1 && curVolt = 2 && curCdclk = 652800 && tsNWr = 0 && tsMWr = 0

    resetMode 13 2 307200 0 0x00000009
    adOnCdclkChange 652800
    let ok2bReqOnly = tsNWr = 0 && tsMWr = 0

    resetMode 13 2 307200 0 -1
    adOnCdclkChange 652800
    let ok2cUnrd = tsNWr = 0 && tsMWr = 0

    // 2d. PW_2 state bit up (0x00000005, state without req) writes exact TS_CDCLK M/N.
    resetMode 13 2 307200 0 0x00000005
    adOnCdclkChange 652800
    let ok2dOn = tsNWr = 1 && tsMWr = 1 && mRd regAudTsCdclkN = 1632 && mRd regAudTsCdclkM = tsMVal

    let fallbackAndGuardOk =
        ok1a && ok1b && ok1c && ok1d && ok1e &&
        ok2aDirect && ok2aFb && ok2bReqOnly && ok2cUnrd && ok2dOn

    // --- 3. Mock-DPCD parity: mdEdpAuxBlcApplyFreq & intelAuxBlcInitEx vblankSync parity ---
    let auxData = 0x64014
    let auxCtl = 0x64010
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    let mutable wr720 = 0
    let mutable wr721 = 0
    let mutable wr722 = 0
    let mutable wr724 = 0
    let mutable wr728 = 0
    let mutable auxCtlReg = 0
    let mutable pendingReply = Array.zeroCreate<byte> 20
    let mutable txBuf = Array.zeroCreate<byte> 20
    let noDelay (_: int) = ()
    let dRead r =
        if r = auxCtl then auxCtlReg
        elif r >= auxData && r < auxData + 20 then
            let off = r - auxData
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let dWrite r v =
        if r >= auxData && r < auxData + 20 then
            let off = r - auxData
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = auxCtl then
            if (v &&& 0x80000000) = 0 then auxCtlReg <- 0
            else
                let isRd = (int txBuf.[0] &&& 0xF0) = 0x90
                let addr = ((int txBuf.[0] &&& 0x0F) <<< 16) ||| (int txBuf.[1] <<< 8) ||| int txBuf.[2]
                let n = int txBuf.[3] + 1
                for i = 0 to 19 do pendingReply.[i] <- 0uy
                if isRd then
                    pendingReply.[0] <- 0uy
                    for i = 0 to n - 1 do
                        pendingReply.[i + 1] <- byte (if dpcd.ContainsKey (addr + i) then dpcd.[addr + i] else 0)
                    auxCtlReg <- 0x40000000 ||| ((n + 1) <<< 20)
                else
                    for i = 0 to n - 1 do dpcd.[addr + i] <- int txBuf.[4 + i]
                    if addr = 0x720 then wr720 <- wr720 + 1
                    elif addr = 0x721 then wr721 <- wr721 + 1
                    elif addr = 0x722 then wr722 <- wr722 + 1
                    elif addr = 0x724 then wr724 <- wr724 + 1
                    elif addr = 0x728 then wr728 <- wr728 + 1
                    pendingReply.[0] <- 0uy
                    auxCtlReg <- 0x40000000 ||| (1 <<< 20)
    let dRead1 addr =
        let struct (ok, b0, _, _, _) = edpAuxDpcdRead4 0 addr 1 dRead dWrite noDelay
        if ok then b0 else -1
    let dWrite1 addr v =
        edpAuxDpcdWrite2 0 addr v 0 1 dRead dWrite noDelay
    let mutable bLsb = 0
    let mutable bEn = 0
    let mutable bFreqCap = 0
    let mutable bVbCap = 0
    let mutable bFreqSet = 0
    let mutable bPwmPn = 0
    let mutable bPct = -1
    let mutable vbtHz = 0
    let resetBlc () =
        dpcd.Clear()
        dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0xE6; dpcd.[0x703] <- 0x00; dpcd.[0x704] <- 0x00
        dpcd.[0x720] <- 0x00; dpcd.[0x721] <- 0x00
        dpcd.[0x722] <- 0x80; dpcd.[0x723] <- 0x00
        dpcd.[0x724] <- 0x0C; dpcd.[0x725] <- 0x08; dpcd.[0x726] <- 0x10; dpcd.[0x728] <- 0x05
        dpcd.[0x72A] <- 0x00; dpcd.[0x72B] <- 0x00; dpcd.[0x72C] <- 0x00
        dpcd.[0x72D] <- 0x00; dpcd.[0x72E] <- 0x00; dpcd.[0x72F] <- 0x00
        wr720 <- 0; wr721 <- 0; wr722 <- 0; wr724 <- 0; wr728 <- 0
        bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0
        bFreqSet <- 0; bPwmPn <- 0; bPct <- -1; vbtHz <- 0
    let probeBlc () =
        bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0; bFreqSet <- 0; bPwmPn <- 0
        let struct (ok, c1, c2, c3, c4) = edpAuxDpcdRead4 0 edpDpcdGeneralCap1 4 dRead dWrite noDelay
        if not ok then 0
        else
            let struct (auxSet, auxEn, lsb, _) = edpAuxBlcDecodeCaps c1 c2 c3 c4
            let struct (fCap, _, vbCap, _, _, _) = edpAuxBlcDecodeFlags c1 c2
            bFreqCap <- if fCap then 1 else 0
            bVbCap <- if vbCap then 1 else 0
            if not auxSet then 0
            else bLsb <- (if lsb then 1 else 0); bEn <- (if auxEn then 1 else 0); 1
    let clearFreqState () =
        bFreqSet <- 0; bPwmPn <- 0; 0
    let probeFreq targetHz =
        if bFreqCap = 0 || targetHz <= 0 then struct (0, 0, 0)
        else
            let struct (okPn, rMin, rMax, _, _) = edpAuxDpcdRead4 0 edpDpcdPwmgenBitCountCapMin 2 dRead dWrite noDelay
            let struct (pnOk, pnMin, pnMax) = if okPn then edpAuxBlcDecodePwmgenRange rMin rMax else struct (false, 0, 0)
            if not pnOk then struct (0, 0, 0)
            else
                let struct (okLo, l0, l1, l2, _) = edpAuxDpcdRead4 0 edpDpcdBacklightFreqCapMinMsb 3 dRead dWrite noDelay
                let struct (okHi, h0, h1, h2, _) = edpAuxDpcdRead4 0 edpDpcdBacklightFreqCapMaxMsb 3 dRead dWrite noDelay
                let capMin = if okLo then edpAuxBlcDecodeFreqCap l0 l1 l2 else -1
                let capMax = if okHi then edpAuxBlcDecodeFreqCap h0 h1 h2 else -1
                if capMin < 0 || capMax < 0 then struct (0, 0, 0)
                else
                    let struct (fitOk, pn, f) = edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMin capMax
                    if fitOk then struct (1, pn, f) else struct (0, 0, 0)
    let setFreq pn freqSet =
        if bFreqCap = 0 || pn < 0 || pn > 16 then 0
        else
            let encF = edpAuxBlcEncodeFreqSet freqSet
            if encF < 0 then 0
            elif not (dWrite1 edpDpcdPwmgenBitCount (pn &&& edpPwmgenBitCountMask)) then clearFreqState ()
            elif not (dWrite1 edpDpcdBacklightFreqSet encF) then clearFreqState ()
            else
                let m = dRead1 edpDpcdBacklightModeSet
                let nm = edpAuxBlcFreqEnVal m true
                if nm < 0 || (nm <> (m &&& 0xFF) && not (dWrite1 edpDpcdBacklightModeSet nm)) then clearFreqState ()
                else bFreqSet <- encF; bPwmPn <- pn; 1
    let applyFreq targetHz =
        let struct (fitOk, pn, f) = probeFreq targetHz
        if fitOk = 1 then setFreq pn f else 0
    let readPct () =
        let lsb = bLsb = 1
        let nB = if lsb then 2 else 1
        let struct (ok, msb, lo, _, _) = edpAuxDpcdRead4 0 edpDpcdBacklightBrightnessMsb nB dRead dWrite noDelay
        if not ok then -1 else edpAuxBlcPctFromLevel (edpAuxBlcDecodeBrightness msb lo lsb) lsb
    let setPct pct =
        let lsb = bLsb = 1
        let lv = edpAuxBlcLevelFromPct pct lsb
        let struct (msb, lo, nB) = edpAuxBlcEncodeBrightness lv lsb
        if edpAuxDpcdWrite2 0 edpDpcdBacklightBrightnessMsb msb lo nB dRead dWrite noDelay then
            bPct <- pct; 1
        else 0
    // Mirrors aligned intelAuxBlcInitEx and mdEdpAuxBlcOnEx identically.
    let runAlignedInit vblankSync =
        if probeBlc () = 1 then
            let curMode = dRead1 edpDpcdBacklightModeSet
            let curCtl = if bEn = 1 then dRead1 edpDpcdDisplayControl else edpBlcEnable
            let alreadyDpcd = curMode >= 0 && (curMode &&& edpBlcModeMask) = edpBlcModeDpcd
            let alreadyOn = curCtl >= 0 && (bEn = 0 || (curCtl &&& edpBlcEnable) <> 0)
            let wantVb = vblankSync && bVbCap = 1
            let pct = if alreadyDpcd && alreadyOn then readPct () else -1
            if alreadyDpcd && alreadyOn && pct >= 0 then
                bPct <- pct; 1
            else
                let freqOk =
                    if bFreqCap = 1 && vbtHz > 0 then applyFreq vbtHz = 1
                    else false
                if setPct 100 = 1 then
                    let m = dRead1 edpDpcdBacklightModeSet
                    let nm = edpAuxBlcModeValEx m true (freqOk && bFreqCap = 1) false
                    let mOk = nm >= 0 && (nm = (m &&& 0xFF) || dWrite1 edpDpcdBacklightModeSet nm)
                    if not mOk then 0
                    elif bEn = 0 then 1
                    else
                        let c = dRead1 edpDpcdDisplayControl
                        let nc = edpAuxBlcDisplayCtlValEx c true wantVb
                        if nc >= 0 && (nc = (c &&& 0xFF) || dWrite1 edpDpcdDisplayControl nc) then 1 else 0
                else 0
        else 0

    // 3a. applyFreq succeeds at 200 Hz, rejects 50 MHz with zero writes, rejects freqAuxCap=0.
    resetBlc()
    let okApplyOk =
        probeBlc () = 1 && applyFreq 200 = 1 && bPwmPn = 16 && bFreqSet = 2 &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2 && dpcd.[0x721] = 0x08 && wr724 = 1 && wr728 = 1
    resetBlc()
    let okApplyOor = probeBlc () = 1 && applyFreq 50000000 = 0 && wr724 = 0 && wr728 = 0
    resetBlc(); dpcd.[0x702] <- 0xC6
    let okApplyNoCap = probeBlc () = 1 && applyFreq 200 = 0 && wr724 = 0 && wr728 = 0

    // 3b. Aligned bring-up with vblankSync=true and 0x702[7]=1 sets 0x720=0x81 and applies freq.
    resetBlc(); vbtHz <- 200
    let okVbOn =
        runAlignedInit true = 1 && bPct = 100 && dpcd.[0x720] = 0x81 && dpcd.[0x721] = 0x0A &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2

    // 3c. freqAuxCap=0 with stale 0x721=0x0A and vblankSync=true clears 0x721[3] AND sets 0x720[7].
    resetBlc(); dpcd.[0x702] <- 0xC6; dpcd.[0x721] <- 0x0A
    let okNoFreqClrVbOn =
        runAlignedInit true = 1 && bFreqCap = 0 && bVbCap = 1 &&
        dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x81 && wr724 = 0 && wr728 = 0

    // 3d. vblankSync=true gated by 0x702[7]=0 keeps 0x720[7] clear; vblankSync=false clears stale 0x720[7].
    resetBlc(); dpcd.[0x702] <- 0x66
    let okVbNoCap = runAlignedInit true = 1 && dpcd.[0x720] = 0x01
    resetBlc(); dpcd.[0x720] <- 0x81
    let okVbClrStale = runAlignedInit false = 1 && dpcd.[0x720] = 0x01

    // 3e. alreadyDpcd && alreadyOn && pct >= 0 with vblankSync=true performs zero DPCD writes.
    resetBlc(); dpcd.[0x720] <- 0x01; dpcd.[0x721] <- 0x02; dpcd.[0x722] <- 0x80
    let okKeepZeroWr =
        runAlignedInit true = 1 && bPct = 50 && dpcd.[0x720] = 0x01 &&
        wr720 = 0 && wr721 = 0 && wr722 = 0 && wr724 = 0 && wr728 = 0

    let blcW18Ok =
        okApplyOk && okApplyOor && okApplyNoCap &&
        okVbOn && okNoFreqClrVbOn && okVbNoCap && okVbClrStale && okKeepZeroWr

    fallbackAndGuardOk && blcW18Ok

// Wave 19:
//  1. Mock-MMIO deferred AUD_TS_CDCLK_M/N sync in adPowerGet on displayVer >= 13
//     (adInitOnce / adOnCdclkChange while PW_2 is down -> adPowerGet brings PW_2 up
//     and immediately programs latest mdCdclk; unchanged mdCdclk with PW_2 already up
//     skips write; external PW_2 drop restores; unreadable regPwrCtl = -1 skips;
//     displayVer = 12 skips AUD_TS_CDCLK_M/N).
//  2. Mock-DPCD regression for factored mdEdpAuxBlcResolveFreq & parity with
//     gpu_intel.fs intelAuxBlcInitEx across vbtBlcHz > 0, BIOS preservation,
//     stale 0x728=0, unreadable curMode=-1, out-of-range vbtBlcHz, freqAuxCap=0,
//     and alreadyDpcd && alreadyOn with pct < 0 vs pct >= 0.
let checkGen9Wave19 () =
    // --- 1. Mock-MMIO adPowerGet deferred AUD_TS_CDCLK_M/N sync ---
    let regPwrCtl = 0x45404
    let regAudFreqCntrl = 0x65900
    let regAudPinBufCtl = 0x48414
    let regAudTsCdclkM = 0x65EA0
    let regAudTsCdclkN = 0x65EA4
    let tsMVal = 60 ||| (1 <<< 31)
    let mmio = System.Collections.Generic.Dictionary<int, int>()
    let mutable curVer = 13
    let mutable curWells = 2
    let mutable curCdclk = 307200
    let mutable aInit = false
    let mutable aFreq = -1
    let mutable aRefs = 0
    let mutable aLastTs = -1
    let mutable tsNWr = 0
    let mutable tsMWr = 0
    let mutable freqWr = 0
    let mutable bufWr = 0
    let mutable failFuse = false
    let mRd r = if mmio.ContainsKey r then mmio.[r] else 0
    let mWr r v =
        if r = regAudTsCdclkN then tsNWr <- tsNWr + 1
        elif r = regAudTsCdclkM then tsMWr <- tsMWr + 1
        elif r = regAudFreqCntrl then freqWr <- freqWr + 1
        elif r = regAudPinBufCtl then bufWr <- bufWr + 1
        mmio.[r] <- v
    let resetAud ver wells cdclk pwrCtl =
        curVer <- ver; curWells <- wells; curCdclk <- cdclk
        aInit <- false; aFreq <- -1; aRefs <- 0; aLastTs <- -1
        tsNWr <- 0; tsMWr <- 0; freqWr <- 0; bufWr <- 0; failFuse <- false
        mmio.Clear()
        mmio.[regPwrCtl] <- pwrCtl
        mmio.[regAudPinBufCtl] <- 0x00000010
    let adAcquireWell idx =
        let pwr = mRd regPwrCtl
        if pwr = -1 || failFuse then 0
        else
            let req = 1 <<< (2 * idx + 1)
            let st = 1 <<< (2 * idx)
            mWr regPwrCtl (pwr ||| req ||| st)
            1
    let adOnCdclkChange newCdclk =
        if aInit && curVer >= 13 then
            let tsN = audioTsCdclkN newCdclk
            if tsN > 0 && audioWellIsOn (mRd regPwrCtl) curWells then
                mWr regAudTsCdclkN tsN
                mWr regAudTsCdclkM tsMVal
                aLastTs <- newCdclk
    let adInitOnce () =
        if not aInit then
            let pwrCtl = if curVer >= 12 then 0 else mRd regPwrCtl
            if audioFreqCntrlShouldCapture curVer pwrCtl curWells then
                aInit <- true
                let saved = if curVer >= 12 then audFreqGen12Val else mRd regAudFreqCntrl
                aFreq <- audioFreqCntrlVal curVer saved
                adOnCdclkChange curCdclk
    let adPowerGet () =
        if aRefs > 0 then
            aRefs <- audioPowerRefNext aRefs 1
        else
            let idx = audioPowerWellIdx curWells
            let wasInit = aInit
            let pwrWasOn = wasInit && curVer >= 13 && audioWellIsOn (mRd regPwrCtl) curWells
            if adAcquireWell idx = 1 then
                adInitOnce ()
                if aFreq <> -1 then mWr regAudFreqCntrl aFreq
                if audioHasPinBufCtl curVer then
                    let curBuf = mRd regAudPinBufCtl
                    if curBuf <> -1 then mWr regAudPinBufCtl (curBuf ||| (1 <<< 31))
                if wasInit && curVer >= 13 && (not pwrWasOn || aLastTs <> curCdclk) then
                    adOnCdclkChange curCdclk
                aRefs <- audioPowerRefNext aRefs 1
    let adPowerPut () =
        aRefs <- audioPowerRefNext aRefs -1

    // 1a. adInitOnce + adOnCdclkChange while PW_2 is down -> adPowerGet brings PW_2 up
    //     and immediately programs latest mdCdclk (652800 -> N=1632).
    resetAud 13 2 307200 0x00000001
    adInitOnce ()
    let ok1aPre = aInit && aFreq = audFreqGen12Val && aLastTs = -1 && tsNWr = 0 && tsMWr = 0
    curCdclk <- 652800
    adOnCdclkChange 652800
    let ok1aMid = aLastTs = -1 && tsNWr = 0 && tsMWr = 0
    adPowerGet ()
    let ok1aPost =
        aRefs = 1 && aLastTs = 652800 && tsNWr = 1 && tsMWr = 1 &&
        freqWr = 1 && bufWr = 1 &&
        mRd regAudTsCdclkN = 1632 && mRd regAudTsCdclkM = tsMVal &&
        mRd regAudFreqCntrl = audFreqGen12Val &&
        (mRd regAudPinBufCtl &&& (1 <<< 31)) <> 0

    // 1b. First adPowerGet when uninitialized writes AUD_TS_CDCLK_M/N exactly once.
    resetAud 13 2 307200 0x00000001
    adPowerGet ()
    let ok1b =
        aInit && aRefs = 1 && aLastTs = 307200 && tsNWr = 1 && tsMWr = 1 &&
        mRd regAudTsCdclkN = 768 && mRd regAudTsCdclkM = tsMVal

    // 1c. adPowerPut -> adPowerGet with unchanged mdCdclk & PW_2 already up skips TS write.
    tsNWr <- 0; tsMWr <- 0
    adPowerPut ()
    adPowerGet ()
    let ok1c = aRefs = 1 && aLastTs = 307200 && tsNWr = 0 && tsMWr = 0

    // 1d. External PW_2 drop with unchanged mdCdclk: adPowerGet restores AUD_TS_CDCLK_M/N.
    tsNWr <- 0; tsMWr <- 0
    adPowerPut ()
    mmio.[regPwrCtl] <- 0x00000001
    adPowerGet ()
    let ok1d =
        aRefs = 1 && aLastTs = 307200 && tsNWr = 1 && tsMWr = 1 &&
        mRd regAudTsCdclkN = 768 && mRd regAudTsCdclkM = tsMVal

    // 1e. adInitOnce while PW_2 down, external PW_2 on (0x00000005), adPowerGet catches up.
    resetAud 13 2 172800 0x00000001
    adInitOnce ()
    mmio.[regPwrCtl] <- 0x00000005
    adPowerGet ()
    let ok1e =
        aRefs = 1 && aLastTs = 172800 && tsNWr = 1 && tsMWr = 1 &&
        mRd regAudTsCdclkN = 432 && mRd regAudTsCdclkM = tsMVal

    // 1f. Unreadable regPwrCtl = -1 skips everything cleanly.
    resetAud 13 2 652800 -1
    adPowerGet ()
    let ok1f =
        not aInit && aRefs = 0 && aLastTs = -1 &&
        tsNWr = 0 && tsMWr = 0 && freqWr = 0 && bufWr = 0

    // 1g. displayVer = 12 (PW_3, wells=1) never writes AUD_TS_CDCLK_M/N.
    resetAud 12 1 652800 0x00000001
    adInitOnce ()
    adOnCdclkChange 652800
    adPowerGet ()
    let ok1g =
        aInit && aRefs = 1 && aLastTs = -1 &&
        freqWr = 1 && bufWr = 1 && tsNWr = 0 && tsMWr = 0

    // 1h. Refcount > 0 bumps PowerRefs with zero TS writes.
    resetAud 13 2 652800 0x0000000D
    adPowerGet ()
    tsNWr <- 0; tsMWr <- 0
    adPowerGet ()
    let ok1h = aRefs = 2 && tsNWr = 0 && tsMWr = 0

    // 1i. Invalid newCdclk (< 400 kHz) preserves LastTsCdclk and writes nothing.
    tsNWr <- 0; tsMWr <- 0
    adOnCdclkChange 399
    let ok1i = aLastTs = 652800 && tsNWr = 0 && tsMWr = 0

    let audioW19Ok =
        ok1aPre && ok1aMid && ok1aPost && ok1b && ok1c &&
        ok1d && ok1e && ok1f && ok1g && ok1h && ok1i

    // --- 2. Mock-DPCD mdEdpAuxBlcResolveFreq & intelAuxBlcInitEx parity ---
    let auxData = 0x64014
    let auxCtl = 0x64010
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    let mutable wr720 = 0
    let mutable wr721 = 0
    let mutable wr722 = 0
    let mutable wr724 = 0
    let mutable wr728 = 0
    let mutable rd724 = 0
    let mutable rd728 = 0
    let mutable failAddr = -1
    let mutable failReadOnly = false
    let mutable auxCtlReg = 0
    let mutable pendingReply = Array.zeroCreate<byte> 20
    let mutable txBuf = Array.zeroCreate<byte> 20
    let noDelay (_: int) = ()
    let dRead r =
        if r = auxCtl then auxCtlReg
        elif r >= auxData && r < auxData + 20 then
            let off = r - auxData
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let dWrite r v =
        if r >= auxData && r < auxData + 20 then
            let off = r - auxData
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = auxCtl then
            if (v &&& 0x80000000) = 0 then auxCtlReg <- 0
            else
                let isRd = (int txBuf.[0] &&& 0xF0) = 0x90
                let addr = ((int txBuf.[0] &&& 0x0F) <<< 16) ||| (int txBuf.[1] <<< 8) ||| int txBuf.[2]
                let n = int txBuf.[3] + 1
                for i = 0 to 19 do pendingReply.[i] <- 0uy
                if addr = failAddr && (not failReadOnly || isRd) then
                    pendingReply.[0] <- 0x20uy // NACK
                    auxCtlReg <- 0x40000000 ||| (1 <<< 20)
                elif isRd then
                    if addr = 0x724 then rd724 <- rd724 + 1
                    elif addr = 0x728 then rd728 <- rd728 + 1
                    pendingReply.[0] <- 0uy
                    for i = 0 to n - 1 do
                        pendingReply.[i + 1] <- byte (if dpcd.ContainsKey (addr + i) then dpcd.[addr + i] else 0)
                    auxCtlReg <- 0x40000000 ||| ((n + 1) <<< 20)
                else
                    for i = 0 to n - 1 do dpcd.[addr + i] <- int txBuf.[4 + i]
                    if addr = 0x720 then wr720 <- wr720 + 1
                    elif addr = 0x721 then wr721 <- wr721 + 1
                    elif addr = 0x722 then wr722 <- wr722 + 1
                    elif addr = 0x724 then wr724 <- wr724 + 1
                    elif addr = 0x728 then wr728 <- wr728 + 1
                    pendingReply.[0] <- 0uy
                    auxCtlReg <- 0x40000000 ||| (1 <<< 20)
    let dRead1 addr =
        let struct (ok, b0, _, _, _) = edpAuxDpcdRead4 0 addr 1 dRead dWrite noDelay
        if ok then b0 else -1
    let dWrite1 addr v =
        edpAuxDpcdWrite2 0 addr v 0 1 dRead dWrite noDelay
    let mutable bLsb = 0
    let mutable bEn = 0
    let mutable bFreqCap = 0
    let mutable bVbCap = 0
    let mutable bFreqSet = 0
    let mutable bPwmPn = 0
    let mutable bPct = -1
    let mutable vbtHz = 0
    let resetBlc () =
        dpcd.Clear()
        dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0xE6; dpcd.[0x703] <- 0x00; dpcd.[0x704] <- 0x00
        dpcd.[0x720] <- 0x00; dpcd.[0x721] <- 0x00
        dpcd.[0x722] <- 0x80; dpcd.[0x723] <- 0x00
        dpcd.[0x724] <- 0x0C; dpcd.[0x725] <- 0x08; dpcd.[0x726] <- 0x10; dpcd.[0x728] <- 0x05
        dpcd.[0x72A] <- 0x00; dpcd.[0x72B] <- 0x00; dpcd.[0x72C] <- 0x00
        dpcd.[0x72D] <- 0x00; dpcd.[0x72E] <- 0x00; dpcd.[0x72F] <- 0x00
        wr720 <- 0; wr721 <- 0; wr722 <- 0; wr724 <- 0; wr728 <- 0
        rd724 <- 0; rd728 <- 0; failAddr <- -1; failReadOnly <- false
        bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0
        bFreqSet <- 0; bPwmPn <- 0; bPct <- -1; vbtHz <- 0
    let probeBlc () =
        bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0; bFreqSet <- 0; bPwmPn <- 0
        let struct (ok, c1, c2, c3, c4) = edpAuxDpcdRead4 0 edpDpcdGeneralCap1 4 dRead dWrite noDelay
        if not ok then 0
        else
            let struct (auxSet, auxEn, lsb, _) = edpAuxBlcDecodeCaps c1 c2 c3 c4
            let struct (fCap, _, vbCap, _, _, _) = edpAuxBlcDecodeFlags c1 c2
            bFreqCap <- if fCap then 1 else 0
            bVbCap <- if vbCap then 1 else 0
            if not auxSet then 0
            else bLsb <- (if lsb then 1 else 0); bEn <- (if auxEn then 1 else 0); 1
    let applyFreq targetHz =
        let struct (okPn, rMin, rMax, _, _) = edpAuxDpcdRead4 0 edpDpcdPwmgenBitCountCapMin 2 dRead dWrite noDelay
        let struct (pnOk, pnMin, pnMax) = if okPn then edpAuxBlcDecodePwmgenRange rMin rMax else struct (false, 0, 0)
        if not pnOk then 0
        else
            let struct (okLo, l0, l1, l2, _) = edpAuxDpcdRead4 0 edpDpcdBacklightFreqCapMinMsb 3 dRead dWrite noDelay
            let struct (okHi, h0, h1, h2, _) = edpAuxDpcdRead4 0 edpDpcdBacklightFreqCapMaxMsb 3 dRead dWrite noDelay
            let capMin = if okLo then edpAuxBlcDecodeFreqCap l0 l1 l2 else -1
            let capMax = if okHi then edpAuxBlcDecodeFreqCap h0 h1 h2 else -1
            if capMin < 0 || capMax < 0 then 0
            else
                let struct (fitOk, pn, f) = edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMin capMax
                let encF = if fitOk then edpAuxBlcEncodeFreqSet f else -1
                if encF < 0 then 0
                elif not (dWrite1 edpDpcdPwmgenBitCount (pn &&& edpPwmgenBitCountMask)) then 0
                elif not (dWrite1 edpDpcdBacklightFreqSet encF) then 0
                else
                    let m = dRead1 edpDpcdBacklightModeSet
                    let nm = edpAuxBlcFreqEnVal m true
                    if nm < 0 || (nm <> (m &&& 0xFF) && not (dWrite1 edpDpcdBacklightModeSet nm)) then 0
                    else bFreqSet <- encF; bPwmPn <- pn; 1
    let preserveBiosFreq curMode =
        if curMode < 0 || (curMode &&& edpBlcFreqAuxSetEn) = 0 then false
        else
            let rawF = dRead1 edpDpcdBacklightFreqSet
            let act = edpAuxBlcBiosFreqAction curMode rawF
            if act = 2 then
                bFreqSet <- edpAuxBlcDecodeFreqSet rawF
                let rawPn = dRead1 edpDpcdPwmgenBitCount
                if rawPn >= 0 then
                    let pn = rawPn &&& edpPwmgenBitCountMask
                    if pn <= 16 then bPwmPn <- pn
                true
            elif act = 1 then true
            else false
    // Mirrors intel_dp.fs mdEdpAuxBlcResolveFreq and gpu_intel.fs intelAuxBlcInitEx freqOk branch.
    let resolveFreq curMode =
        if bFreqCap = 1 && vbtHz > 0 then
            applyFreq vbtHz = 1
        elif bFreqCap = 1 && curMode >= 0 then
            preserveBiosFreq curMode
        else false
    let readPct () =
        let lsb = bLsb = 1
        let nB = if lsb then 2 else 1
        let struct (ok, msb, lo, _, _) = edpAuxDpcdRead4 0 edpDpcdBacklightBrightnessMsb nB dRead dWrite noDelay
        if not ok then -1 else edpAuxBlcPctFromLevel (edpAuxBlcDecodeBrightness msb lo lsb) lsb
    let setPct pct =
        let lsb = bLsb = 1
        let lv = edpAuxBlcLevelFromPct pct lsb
        let struct (msb, lo, nB) = edpAuxBlcEncodeBrightness lv lsb
        if edpAuxDpcdWrite2 0 edpDpcdBacklightBrightnessMsb msb lo nB dRead dWrite noDelay then
            bPct <- pct; 1
        else 0
    let runOnEx vblankSync =
        if probeBlc () = 1 then
            let curMode = dRead1 edpDpcdBacklightModeSet
            let curCtl = if bEn = 1 then dRead1 edpDpcdDisplayControl else edpBlcEnable
            let alreadyDpcd = curMode >= 0 && (curMode &&& edpBlcModeMask) = edpBlcModeDpcd
            let alreadyOn = curCtl >= 0 && (bEn = 0 || (curCtl &&& edpBlcEnable) <> 0)
            let wantVb = vblankSync && bVbCap = 1
            let pct = if alreadyDpcd && alreadyOn then readPct () else -1
            if alreadyDpcd && alreadyOn && pct >= 0 then
                if bFreqCap = 1 && vbtHz = 0 then
                    let _ = preserveBiosFreq curMode
                    ()
                bPct <- pct; 1
            else
                let freqOk = resolveFreq curMode
                if setPct 100 = 1 then
                    let m = dRead1 edpDpcdBacklightModeSet
                    let nm = edpAuxBlcModeValEx m true (freqOk && bFreqCap = 1) false
                    let mOk = nm >= 0 && (nm = (m &&& 0xFF) || dWrite1 edpDpcdBacklightModeSet nm)
                    if not mOk then 0
                    elif bEn = 0 then 1
                    else
                        let c = dRead1 edpDpcdDisplayControl
                        let nc = edpAuxBlcDisplayCtlValEx c true wantVb
                        if nc >= 0 && (nc = (c &&& 0xFF) || dWrite1 edpDpcdDisplayControl nc) then 1 else 0
                else 0
        else 0

    // 2a. vbtBlcHz = 200 applies freq and sets 0x721[3].
    resetBlc (); vbtHz <- 200; dpcd.[0x721] <- 0x02
    let ok2a =
        runOnEx true = 1 && bPwmPn = 16 && bFreqSet = 2 &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2 && dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x81

    // 2b. vbtBlcHz = 0 with BIOS 0x721=0x0A, 0x728=0x05 preserves BIOS freq with zero 0x724/0x728 writes.
    resetBlc (); dpcd.[0x721] <- 0x0A; dpcd.[0x728] <- 0x05; dpcd.[0x724] <- 0x0C
    let ok2b =
        runOnEx false = 1 && bFreqSet = 5 && bPwmPn = 12 &&
        wr724 = 0 && wr728 = 0 && dpcd.[0x721] = 0x0A

    // 2c. vbtBlcHz = 0 with BIOS 0x721=0x08, 0x728=0x00 clears 0x721[3].
    resetBlc (); dpcd.[0x721] <- 0x08; dpcd.[0x728] <- 0x00
    let ok2c = runOnEx false = 1 && dpcd.[0x721] = 0x02 && wr724 = 0 && wr728 = 0

    // 2d. resolveFreq with curMode = -1 returns false without touching 0x724/0x728.
    resetBlc (); bFreqCap <- 1
    let ok2d = not (resolveFreq -1) && rd724 = 0 && rd728 = 0 && wr724 = 0 && wr728 = 0

    // 2e. Out-of-range vbtBlcHz = 50000000 fails resolveFreq with zero 0x724/0x728 writes.
    resetBlc (); vbtHz <- 50000000; dpcd.[0x721] <- 0x08; dpcd.[0x728] <- 0x05
    let ok2e = runOnEx false = 1 && dpcd.[0x721] = 0x02 && wr724 = 0 && wr728 = 0

    // 2f. freqAuxCap = 0 with stale 0x721=0x0A clears 0x721[3] and honors vblankSync.
    resetBlc (); vbtHz <- 200; dpcd.[0x702] <- 0xC6; dpcd.[0x721] <- 0x0A
    let ok2f = runOnEx true = 1 && dpcd.[0x721] = 0x02 && dpcd.[0x720] = 0x81 && wr724 = 0 && wr728 = 0

    // 2g. alreadyDpcd && alreadyOn && pct < 0 falls through to resolveFreq, preserves BIOS freq,
    //     sets brightness 100%, and applies vblankSync (0x720=0x81).
    resetBlc (); dpcd.[0x720] <- 0x01; dpcd.[0x721] <- 0x0A; dpcd.[0x724] <- 0x0C; dpcd.[0x728] <- 0x05
    failAddr <- 0x722; failReadOnly <- true
    let ok2g =
        runOnEx true = 1 && bPct = 100 && bFreqSet = 5 && bPwmPn = 12 &&
        dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x81 && wr724 = 0 && wr728 = 0 && wr722 = 1

    // 2h. alreadyDpcd && alreadyOn && pct >= 0 preserves BIOS freq metadata with zero DPCD writes.
    resetBlc (); dpcd.[0x720] <- 0x01; dpcd.[0x721] <- 0x0A; dpcd.[0x724] <- 0x0C; dpcd.[0x728] <- 0x05; dpcd.[0x722] <- 0x80
    let ok2h =
        runOnEx true = 1 && bPct = 50 && bFreqSet = 5 && bPwmPn = 12 &&
        wr720 = 0 && wr721 = 0 && wr722 = 0 && wr724 = 0 && wr728 = 0

    let blcW19Ok = ok2a && ok2b && ok2c && ok2d && ok2e && ok2f && ok2g && ok2h
    audioW19Ok && blcW19Ok

// Wave 20:
//  1. Mock-MMIO adPowerGet with adAcquireWell returning struct (ok, pwrBefore)
//     and shared audioShouldSyncTsCdclk predicate: asserts single pre-acquire
//     regPwrCtl read, exact rollback on fuse-PG failure, negative non-(-1)
//     pwrBefore bit-31 safety, invalid CDCLK skipping adOnCdclkChange MMIO
//     reads, and unreadable regPwrCtl = -1 performing exactly 1 read.
//  2. Mock-DPCD regression for mirrored gpu_intel.fs intelAuxBlcResolveFreq
//     matching intel_dp.fs mdEdpAuxBlcResolveFreq across okM=false (curMode=-1),
//     vbtBlcHz>0, BIOS freq preservation, stale 0x728=0, 0x728 read NACK,
//     freqAuxCap=0, and full init parity (pct<0 vs pct>=0).
let checkGen9Wave20 () =
    // --- 1. Mock-MMIO adAcquireWell struct (ok, pwrBefore) & audioShouldSyncTsCdclk ---
    let regPwrCtl = 0x45404
    let regAudFreqCntrl = 0x65900
    let regAudPinBufCtl = 0x48414
    let regAudTsCdclkM = 0x65EA0
    let regAudTsCdclkN = 0x65EA4
    let tsMVal = 60 ||| (1 <<< 31)
    let mmio = System.Collections.Generic.Dictionary<int, int>()
    let mutable curVer = 13
    let mutable curWells = 2
    let mutable curCdclk = 307200
    let mutable aInit = false
    let mutable aFreq = -1
    let mutable aRefs = 0
    let mutable aWellOwned = false
    let mutable aLastTs = -1
    let mutable pwrRd = 0
    let mutable pwrPreRd = 0
    let mutable tsNWr = 0
    let mutable tsMWr = 0
    let mutable freqWr = 0
    let mutable bufWr = 0
    let mutable wellOffCalls = 0
    let mutable failFuse = false
    let mutable pipesBcActive = false
    let mRd r =
        if r = regPwrCtl then pwrRd <- pwrRd + 1
        if mmio.ContainsKey r then mmio.[r] else 0
    let mWr r v =
        if r = regAudTsCdclkN then tsNWr <- tsNWr + 1
        elif r = regAudTsCdclkM then tsMWr <- tsMWr + 1
        elif r = regAudFreqCntrl then freqWr <- freqWr + 1
        elif r = regAudPinBufCtl then bufWr <- bufWr + 1
        mmio.[r] <- v
    let resetAud ver wells cdclk pwrCtl =
        curVer <- ver; curWells <- wells; curCdclk <- cdclk
        aInit <- false; aFreq <- -1; aRefs <- 0; aWellOwned <- false; aLastTs <- -1
        pwrRd <- 0; pwrPreRd <- 0; tsNWr <- 0; tsMWr <- 0; freqWr <- 0; bufWr <- 0
        wellOffCalls <- 0; failFuse <- false; pipesBcActive <- false
        mmio.Clear()
        mmio.[regPwrCtl] <- pwrCtl
        mmio.[regAudPinBufCtl] <- 0x00000010
    let adWellOff idx =
        wellOffCalls <- wellOffCalls + 1
        let pwr = mRd regPwrCtl
        let nv = audioWellDisableVal pwr curWells
        if nv <> -1 then mWr regPwrCtl nv
        let _ = idx
        1
    let adAcquireWell idx =
        let pwrBefore = mRd regPwrCtl
        pwrPreRd <- pwrRd
        if pwrBefore = -1 then struct (0, -1)
        else
            let reqBit = 1 <<< (2 * idx + 1)
            let stateBit = 1 <<< (2 * idx)
            let wasRequested = (pwrBefore &&& reqBit) <> 0
            let wasOn = (pwrBefore &&& stateBit) <> 0
            mWr regPwrCtl (pwrBefore ||| reqBit ||| stateBit)
            let f = if failFuse then 0 else 1
            if f = 1 then
                if curWells = 3 && not wasRequested && not wasOn then
                    aWellOwned <- true
                struct (1, pwrBefore)
            else
                if audioShouldReleaseWell curWells (not wasRequested && not wasOn) aRefs 0 false then
                    let pwrNow = mRd regPwrCtl
                    if pwrNow <> -1 && (pwrNow &&& reqBit) <> 0 && not pipesBcActive then
                        let _ = adWellOff idx
                        ()
                struct (0, pwrBefore)
    let adOnCdclkChange newCdclk =
        if aInit && curVer >= 13 then
            let tsN = audioTsCdclkN newCdclk
            if tsN > 0 && audioWellIsOn (mRd regPwrCtl) curWells then
                mWr regAudTsCdclkN tsN
                mWr regAudTsCdclkM tsMVal
                aLastTs <- newCdclk
    let adInitOnce () =
        if not aInit then
            let pwrCtl = if curVer >= 12 then 0 else mRd regPwrCtl
            if audioFreqCntrlShouldCapture curVer pwrCtl curWells then
                aInit <- true
                let saved = if curVer >= 12 then audFreqGen12Val else mRd regAudFreqCntrl
                aFreq <- audioFreqCntrlVal curVer saved
                adOnCdclkChange curCdclk
    let adPowerGet () =
        if aRefs > 0 then
            aRefs <- audioPowerRefNext aRefs 1
        else
            let idx = audioPowerWellIdx curWells
            let wasInit = aInit
            let struct (ok, pwrBefore) = adAcquireWell idx
            if ok = 1 then
                let pwrWasOn = audioWellIsOn pwrBefore curWells
                adInitOnce ()
                if aFreq <> -1 then mWr regAudFreqCntrl aFreq
                if audioHasPinBufCtl curVer then
                    let curBuf = mRd regAudPinBufCtl
                    if curBuf <> -1 then mWr regAudPinBufCtl (curBuf ||| (1 <<< 31))
                if audioShouldSyncTsCdclk wasInit curVer pwrWasOn aLastTs curCdclk then
                    adOnCdclkChange curCdclk
                aRefs <- audioPowerRefNext aRefs 1

    // 1a. Initialized, PW_2 off -> adPowerGet does exactly 1 pre-acquire regPwrCtl read,
    //     programs TS (768), and finishes with 2 total reads (pre-acquire + adOnCdclkChange confirm).
    resetAud 13 2 307200 0x00000001
    adInitOnce ()
    pwrRd <- 0; pwrPreRd <- 0; tsNWr <- 0; tsMWr <- 0
    adPowerGet ()
    let ok1a =
        pwrPreRd = 1 && pwrRd = 2 && aRefs = 1 && aLastTs = 307200 &&
        tsNWr = 1 && tsMWr = 1 && mRd regAudTsCdclkN = 768 && mRd regAudTsCdclkM = tsMVal

    // 1b. Initialized, PW_2 already on, unchanged CDCLK -> exactly 1 regPwrCtl read total, 0 TS writes.
    pwrRd <- 0; pwrPreRd <- 0; tsNWr <- 0; tsMWr <- 0
    aRefs <- 0
    adPowerGet ()
    let ok1b =
        pwrPreRd = 1 && pwrRd = 1 && aRefs = 1 && aLastTs = 307200 &&
        tsNWr = 0 && tsMWr = 0

    // 1c. Initialized, PW_2 already on, changed CDCLK -> 1 pre-acquire read, TS updated to 1632.
    pwrRd <- 0; pwrPreRd <- 0; tsNWr <- 0; tsMWr <- 0
    aRefs <- 0; curCdclk <- 652800
    adPowerGet ()
    let ok1c =
        pwrPreRd = 1 && pwrRd = 2 && aRefs = 1 && aLastTs = 652800 &&
        tsNWr = 1 && tsMWr = 1 && mRd regAudTsCdclkN = 1632

    // 1d. Invalid curCdclk = 399 with PW_2 off -> audioShouldSyncTsCdclk rejects,
    //     only 1 regPwrCtl read total, 0 TS writes.
    resetAud 13 2 307200 0x00000001
    adInitOnce ()
    curCdclk <- 399; pwrRd <- 0; pwrPreRd <- 0; tsNWr <- 0; tsMWr <- 0
    adPowerGet ()
    let ok1d =
        pwrPreRd = 1 && pwrRd = 1 && aRefs = 1 && aLastTs = -1 &&
        tsNWr = 0 && tsMWr = 0

    // 1e. Unreadable regPwrCtl = -1 -> exactly 1 regPwrCtl read total (not 2), zero writes.
    resetAud 13 2 652800 -1
    adPowerGet ()
    let ok1e =
        pwrPreRd = 1 && pwrRd = 1 && not aInit && aRefs = 0 && aLastTs = -1 &&
        tsNWr = 0 && tsMWr = 0 && freqWr = 0 && bufWr = 0

    // 1f. pwSkl (wells=3) fuse-PG failure with PW_2 off -> rolls back PW_2 cleanly,
    //     WellOwned stays false, zero init/TS/freq writes.
    resetAud 9 3 450000 0x00000001
    failFuse <- true
    adPowerGet ()
    let ok1f =
        pwrPreRd = 1 && wellOffCalls = 1 && not aWellOwned && not aInit &&
        aRefs = 0 && freqWr = 0 && bufWr = 0 && tsNWr = 0 &&
        (mRd regPwrCtl &&& 0x08) = 0

    // 1g. Bit-31 set in pwrBefore (0x80000005, negative int != -1) is treated as valid readable state.
    resetAud 13 2 172800 (int 0x80000001u)
    adInitOnce ()
    pwrRd <- 0; pwrPreRd <- 0; tsNWr <- 0; tsMWr <- 0
    adPowerGet ()
    let ok1g =
        pwrPreRd = 1 && aRefs = 1 && aLastTs = 172800 &&
        tsNWr = 1 && tsMWr = 1 && mRd regAudTsCdclkN = 432 &&
        (mRd regPwrCtl &&& int 0x80000000u) <> 0

    // 1h. pwSkl (wells=3) success with PW_2 off sets WellOwned = true and preserves pwrBefore.
    resetAud 9 3 450000 0x00000001
    let struct (ok1hRes, pwr1h) = adAcquireWell (audioPowerWellIdx 3)
    let ok1h = ok1hRes = 1 && pwr1h = 0x00000001 && aWellOwned && wellOffCalls = 0

    let audioW20Ok = ok1a && ok1b && ok1c && ok1d && ok1e && ok1f && ok1g && ok1h

    // --- 2. Mock-DPCD intelAuxBlcResolveFreq parity with mdEdpAuxBlcResolveFreq ---
    let auxData = 0x64014
    let auxCtl = 0x64010
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    let mutable wr720 = 0
    let mutable wr721 = 0
    let mutable wr722 = 0
    let mutable wr724 = 0
    let mutable wr728 = 0
    let mutable rd724 = 0
    let mutable rd728 = 0
    let mutable failAddr = -1
    let mutable failReadOnly = false
    let mutable auxCtlReg = 0
    let mutable pendingReply = Array.zeroCreate<byte> 20
    let mutable txBuf = Array.zeroCreate<byte> 20
    let noDelay (_: int) = ()
    let dRead r =
        if r = auxCtl then auxCtlReg
        elif r >= auxData && r < auxData + 20 then
            let off = r - auxData
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let dWrite r v =
        if r >= auxData && r < auxData + 20 then
            let off = r - auxData
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = auxCtl then
            if (v &&& 0x80000000) = 0 then auxCtlReg <- 0
            else
                let isRd = (int txBuf.[0] &&& 0xF0) = 0x90
                let addr = ((int txBuf.[0] &&& 0x0F) <<< 16) ||| (int txBuf.[1] <<< 8) ||| int txBuf.[2]
                let n = int txBuf.[3] + 1
                for i = 0 to 19 do pendingReply.[i] <- 0uy
                if addr = failAddr && (not failReadOnly || isRd) then
                    pendingReply.[0] <- 0x20uy // NACK
                    auxCtlReg <- 0x40000000 ||| (1 <<< 20)
                elif isRd then
                    if addr = 0x724 then rd724 <- rd724 + 1
                    elif addr = 0x728 then rd728 <- rd728 + 1
                    pendingReply.[0] <- 0uy
                    for i = 0 to n - 1 do
                        pendingReply.[i + 1] <- byte (if dpcd.ContainsKey (addr + i) then dpcd.[addr + i] else 0)
                    auxCtlReg <- 0x40000000 ||| ((n + 1) <<< 20)
                else
                    for i = 0 to n - 1 do dpcd.[addr + i] <- int txBuf.[4 + i]
                    if addr = 0x720 then wr720 <- wr720 + 1
                    elif addr = 0x721 then wr721 <- wr721 + 1
                    elif addr = 0x722 then wr722 <- wr722 + 1
                    elif addr = 0x724 then wr724 <- wr724 + 1
                    elif addr = 0x728 then wr728 <- wr728 + 1
                    pendingReply.[0] <- 0uy
                    auxCtlReg <- 0x40000000 ||| (1 <<< 20)
    let dRead4 addr n = edpAuxDpcdRead4 0 addr n dRead dWrite noDelay
    let dRead1 addr =
        let struct (ok, b0, _, _, _) = dRead4 addr 1
        if ok then b0 else -1
    let dWrite1 addr v = edpAuxDpcdWrite2 0 addr v 0 1 dRead dWrite noDelay
    let mutable bLsb = 0
    let mutable bEn = 0
    let mutable bFreqCap = 0
    let mutable bVbCap = 0
    let mutable bFreqSet = 0
    let mutable bPwmPn = 0
    let mutable bPct = -1
    let mutable vbtHz = 0
    let resetBlc () =
        dpcd.Clear()
        dpcd.[0x701] <- 0x05; dpcd.[0x702] <- 0xE6; dpcd.[0x703] <- 0x00; dpcd.[0x704] <- 0x00
        dpcd.[0x720] <- 0x00; dpcd.[0x721] <- 0x00
        dpcd.[0x722] <- 0x80; dpcd.[0x723] <- 0x00
        dpcd.[0x724] <- 0x0C; dpcd.[0x725] <- 0x08; dpcd.[0x726] <- 0x10; dpcd.[0x728] <- 0x05
        dpcd.[0x72A] <- 0x00; dpcd.[0x72B] <- 0x00; dpcd.[0x72C] <- 0x00
        dpcd.[0x72D] <- 0x00; dpcd.[0x72E] <- 0x00; dpcd.[0x72F] <- 0x00
        wr720 <- 0; wr721 <- 0; wr722 <- 0; wr724 <- 0; wr728 <- 0
        rd724 <- 0; rd728 <- 0; failAddr <- -1; failReadOnly <- false
        bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0
        bFreqSet <- 0; bPwmPn <- 0; bPct <- -1; vbtHz <- 0
    let probeBlc () =
        bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0; bFreqSet <- 0; bPwmPn <- 0
        let struct (ok, c1, c2, c3, c4) = dRead4 edpDpcdGeneralCap1 4
        if not ok then 0
        else
            let struct (auxSet, auxEn, lsb, _) = edpAuxBlcDecodeCaps c1 c2 c3 c4
            let struct (fCap, _, vbCap, _, _, _) = edpAuxBlcDecodeFlags c1 c2
            bFreqCap <- if fCap then 1 else 0
            bVbCap <- if vbCap then 1 else 0
            if not auxSet then 0
            else bLsb <- (if lsb then 1 else 0); bEn <- (if auxEn then 1 else 0); 1
    let setFreq targetHz =
        if bFreqCap = 0 || targetHz <= 0 then 0
        else
            let struct (okPn, rMin, rMax, _, _) = dRead4 edpDpcdPwmgenBitCountCapMin 2
            let struct (pnOk, pnMin, pnMax) = if okPn then edpAuxBlcDecodePwmgenRange rMin rMax else struct (false, 0, 0)
            if not pnOk then 0
            else
                let struct (okLo, l0, l1, l2, _) = dRead4 edpDpcdBacklightFreqCapMinMsb 3
                let struct (okHi, h0, h1, h2, _) = dRead4 edpDpcdBacklightFreqCapMaxMsb 3
                let capMin = if okLo then edpAuxBlcDecodeFreqCap l0 l1 l2 else -1
                let capMax = if okHi then edpAuxBlcDecodeFreqCap h0 h1 h2 else -1
                if capMin < 0 || capMax < 0 then 0
                else
                    let struct (fitOk, pn, f) = edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMin capMax
                    let encF = if fitOk then edpAuxBlcEncodeFreqSet f else -1
                    if encF < 0 then 0
                    elif not (dWrite1 edpDpcdPwmgenBitCount (pn &&& edpPwmgenBitCountMask)) then 0
                    elif not (dWrite1 edpDpcdBacklightFreqSet encF) then 0
                    else
                        let struct (okM, m, _, _, _) = dRead4 edpDpcdBacklightModeSet 1
                        let nm = if okM then edpAuxBlcFreqEnVal m true else -1
                        if nm < 0 || (nm <> (m &&& 0xFF) && not (dWrite1 edpDpcdBacklightModeSet nm)) then 0
                        else bFreqSet <- encF; bPwmPn <- pn; 1
    let preserveBiosFreq c721 =
        if c721 < 0 || (c721 &&& edpBlcFreqAuxSetEn) = 0 then false
        else
            let struct (okF, rawF, _, _, _) = dRead4 edpDpcdBacklightFreqSet 1
            let raw = if okF then rawF else -1
            let act = edpAuxBlcBiosFreqAction c721 raw
            if act = 2 then
                bFreqSet <- edpAuxBlcDecodeFreqSet raw
                let struct (okPn, rawPn, _, _, _) = dRead4 edpDpcdPwmgenBitCount 1
                if okPn && rawPn >= 0 then
                    let pn = rawPn &&& edpPwmgenBitCountMask
                    if pn <= 16 then bPwmPn <- pn
                true
            elif act = 1 then true
            else false
    // Mirrors gpu_intel.fs intelAuxBlcResolveFreq (matching intel_dp.fs mdEdpAuxBlcResolveFreq).
    let intelAuxBlcResolveFreq curMode =
        if bFreqCap = 1 && vbtHz > 0 then
            setFreq vbtHz = 1
        elif bFreqCap = 1 && curMode >= 0 then
            preserveBiosFreq curMode
        else false
    let readPct () =
        let lsb = bLsb = 1
        let nB = if lsb then 2 else 1
        let struct (ok, msb, lo, _, _) = dRead4 edpDpcdBacklightBrightnessMsb nB
        if not ok then -1 else edpAuxBlcPctFromLevel (edpAuxBlcDecodeBrightness msb lo lsb) lsb
    let setPct pct =
        let lsb = bLsb = 1
        let lv = edpAuxBlcLevelFromPct pct lsb
        let struct (msb, lo, nB) = edpAuxBlcEncodeBrightness lv lsb
        if edpAuxDpcdWrite2 0 edpDpcdBacklightBrightnessMsb msb lo nB dRead dWrite noDelay then
            bPct <- pct; 1
        else 0
    // Mirrors gpu_intel.fs intelAuxBlcInitEx calling intelAuxBlcResolveFreq curMode.
    let runInitEx vblankSync =
        if probeBlc () = 1 then
            let struct (okM, c721, _, _, _) = dRead4 edpDpcdBacklightModeSet 1
            let curMode = if okM then c721 else -1
            let struct (okC, c720, _, _, _) =
                if bEn = 1 then dRead4 edpDpcdDisplayControl 1
                else struct (true, edpBlcEnable, 0, 0, 0)
            let alreadyDpcd = okM && (c721 &&& edpBlcModeMask) = edpBlcModeDpcd
            let alreadyOn = okC && (bEn = 0 || (c720 &&& edpBlcEnable) <> 0)
            let wantVb = vblankSync && bVbCap = 1
            let pct = if alreadyDpcd && alreadyOn then readPct () else -1
            if alreadyDpcd && alreadyOn && pct >= 0 then
                if bFreqCap = 1 && vbtHz = 0 then
                    let _ = preserveBiosFreq c721
                    ()
                bPct <- pct; 1
            else
                let freqOk = intelAuxBlcResolveFreq curMode
                if setPct 100 = 1 then
                    let m = dRead1 edpDpcdBacklightModeSet
                    let nm = edpAuxBlcModeValEx m true (freqOk && bFreqCap = 1) false
                    let mOk = nm >= 0 && (nm = (m &&& 0xFF) || dWrite1 edpDpcdBacklightModeSet nm)
                    if not mOk then 0
                    elif bEn = 0 then 1
                    else
                        let c = dRead1 edpDpcdDisplayControl
                        let nc = edpAuxBlcDisplayCtlValEx c true wantVb
                        if nc >= 0 && (nc = (c &&& 0xFF) || dWrite1 edpDpcdDisplayControl nc) then 1 else 0
                else 0
        else 0

    // 2a. okM=false -> curMode=-1 skips preserveBiosFreq (zero 0x724/0x728 reads/writes).
    resetBlc (); bFreqCap <- 1
    let ok2a = not (intelAuxBlcResolveFreq -1) && rd724 = 0 && rd728 = 0 && wr724 = 0 && wr728 = 0

    // 2b. vbtBlcHz = 200 with curMode = -1 still applies vbtBlcHz (0x724=16, 0x728=2).
    resetBlc (); bFreqCap <- 1; vbtHz <- 200; dpcd.[0x721] <- 0x02
    let ok2b =
        intelAuxBlcResolveFreq -1 && bPwmPn = 16 && bFreqSet = 2 &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2 && dpcd.[0x721] = 0x0A

    // 2c. vbtBlcHz = 0, BIOS 0x721=0x0A, 0x728=0x05 preserves BIOS freq with zero 0x724/0x728 writes.
    resetBlc (); bFreqCap <- 1; dpcd.[0x721] <- 0x0A; dpcd.[0x728] <- 0x05; dpcd.[0x724] <- 0x0C
    let ok2c =
        intelAuxBlcResolveFreq 0x0A && bFreqSet = 5 && bPwmPn = 12 &&
        wr724 = 0 && wr728 = 0 && dpcd.[0x721] = 0x0A

    // 2d. vbtBlcHz = 0, BIOS 0x721=0x08, 0x728=0x00 returns false (caller clears 0x721[3]).
    resetBlc (); bFreqCap <- 1; dpcd.[0x721] <- 0x08; dpcd.[0x728] <- 0x00
    let ok2d = not (intelAuxBlcResolveFreq 0x08) && wr724 = 0 && wr728 = 0

    // 2e. vbtBlcHz = 0, BIOS 0x721=0x0A, 0x728 read NACK keeps 0x721[3] (returns true, 0 writes).
    resetBlc (); bFreqCap <- 1; dpcd.[0x721] <- 0x0A; failAddr <- 0x728; failReadOnly <- true
    let ok2e =
        intelAuxBlcResolveFreq 0x0A && rd724 = 0 &&
        wr721 = 0 && wr724 = 0 && wr728 = 0 && bFreqSet = 0

    // 2f. freqAuxCap = 0 returns false with zero 0x724/0x728 reads/writes even with vbtBlcHz > 0.
    resetBlc (); bFreqCap <- 0; vbtHz <- 200
    let ok2f = not (intelAuxBlcResolveFreq 0x0A) && rd724 = 0 && rd728 = 0 && wr724 = 0 && wr728 = 0

    // 2g. Full runInitEx parity: alreadyDpcd && alreadyOn && pct < 0 preserves BIOS freq and applies vblankSync.
    resetBlc (); dpcd.[0x720] <- 0x01; dpcd.[0x721] <- 0x0A; dpcd.[0x724] <- 0x0C; dpcd.[0x728] <- 0x05
    failAddr <- 0x722; failReadOnly <- true
    let ok2g =
        runInitEx true = 1 && bPct = 100 && bFreqSet = 5 && bPwmPn = 12 &&
        dpcd.[0x721] = 0x0A && dpcd.[0x720] = 0x81 && wr724 = 0 && wr728 = 0 && wr722 = 1

    // 2h. Full runInitEx parity: alreadyDpcd && alreadyOn && pct >= 0 performs zero DPCD writes.
    resetBlc (); dpcd.[0x720] <- 0x01; dpcd.[0x721] <- 0x0A; dpcd.[0x724] <- 0x0C; dpcd.[0x728] <- 0x05; dpcd.[0x722] <- 0x80
    let ok2h =
        runInitEx true = 1 && bPct = 50 && bFreqSet = 5 && bPwmPn = 12 &&
        wr720 = 0 && wr721 = 0 && wr722 = 0 && wr724 = 0 && wr728 = 0

    let blcW20Ok = ok2a && ok2b && ok2c && ok2d && ok2e && ok2f && ok2g && ok2h
    audioW20Ok && blcW20Ok

// Wave 21:
//  1. Mock-DPCD regression comparing intelAuxBlcSetFreq (edpAuxDpcdRead4/Write2)
//     vs mdEdpAuxBlcSetFreq (dpcdRead1/Write1) via shared edpAuxBlcProgramFreq
//     across pre-read, write NACK, PWMGEN 0x724 readback mismatch/error rollback,
//     0x728/0x721 rollback, 0x721 already-set skip, invalid bounds, and port!=0.
//  2. Mock-DPCD regression for gpu_intel.fs intelAuxBlcInitEx (port, vblankSync)
//     return status propagation (0/1) and port parameterization.
let checkGen9Wave21 () =
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    let mutable wr720 = 0
    let mutable wr721 = 0
    let mutable wr722 = 0
    let mutable wr724 = 0
    let mutable wr728 = 0
    let mutable totalRd = 0
    let mutable totalWr = 0
    let mutable failAddr = -1
    let mutable failReadOnly = false
    let mutable failWriteOnly = false
    let mutable failNthReadAddr = -1
    let mutable failNthReadSkip = 0
    let mutable nthReadSeen = 0
    let mutable clamp724Val = -1
    let mutable clamp724Once = false
    let mutable activePort = 0
    let mutable lastPort = -1
    let mutable auxCtlReg = 0
    let pendingReply = Array.zeroCreate<byte> 20
    let txBuf = Array.zeroCreate<byte> 20
    let noDelay (_: int) = ()
    let key port addr = (port <<< 20) ||| addr
    let auxCtlOf port = 0x64010 + port * 0x100
    let auxDataOf port = 0x64014 + port * 0x100
    let resetState () =
        dpcd.Clear()
        for p = 0 to 1 do
            dpcd.[key p 0x701] <- 0x05; dpcd.[key p 0x702] <- 0xE6
            dpcd.[key p 0x703] <- 0x00; dpcd.[key p 0x704] <- 0x00
            dpcd.[key p 0x720] <- 0x00; dpcd.[key p 0x721] <- 0x02
            dpcd.[key p 0x722] <- 0x80; dpcd.[key p 0x723] <- 0x00
            dpcd.[key p 0x724] <- 0x0C; dpcd.[key p 0x725] <- 0x08
            dpcd.[key p 0x726] <- 0x10; dpcd.[key p 0x728] <- 0x05
        wr720 <- 0; wr721 <- 0; wr722 <- 0; wr724 <- 0; wr728 <- 0
        totalRd <- 0; totalWr <- 0
        failAddr <- -1; failReadOnly <- false; failWriteOnly <- false
        failNthReadAddr <- -1; failNthReadSkip <- 0; nthReadSeen <- 0
        clamp724Val <- -1; clamp724Once <- false
        activePort <- 0; lastPort <- -1; auxCtlReg <- 0
    let handleRead port addr =
        totalRd <- totalRd + 1
        lastPort <- port
        if addr = failAddr && not failWriteOnly then -1
        elif addr = failNthReadAddr then
            nthReadSeen <- nthReadSeen + 1
            if nthReadSeen > failNthReadSkip then -1
            else (if dpcd.ContainsKey (key port addr) then dpcd.[key port addr] else 0)
        else (if dpcd.ContainsKey (key port addr) then dpcd.[key port addr] else 0)
    let handleWrite port addr v =
        totalWr <- totalWr + 1
        lastPort <- port
        if addr = failAddr && not failReadOnly then false
        else
            let storeVal =
                if addr = edpDpcdPwmgenBitCount && clamp724Val >= 0 then
                    let cv = clamp724Val
                    if clamp724Once then clamp724Val <- -1
                    cv
                else v &&& 0xFF
            dpcd.[key port addr] <- storeVal
            if addr = 0x720 then wr720 <- wr720 + 1
            elif addr = 0x721 then wr721 <- wr721 + 1
            elif addr = 0x722 then wr722 <- wr722 + 1
            elif addr = 0x724 then wr724 <- wr724 + 1
            elif addr = 0x728 then wr728 <- wr728 + 1
            true
    let dRead r =
        let auxCtl = auxCtlOf activePort
        let auxData = auxDataOf activePort
        if r = auxCtl then auxCtlReg
        elif r >= auxData && r < auxData + 20 then
            let off = r - auxData
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let dWrite r v =
        let auxCtl = auxCtlOf activePort
        let auxData = auxDataOf activePort
        if r >= auxData && r < auxData + 20 then
            let off = r - auxData
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = auxCtl then
            if (v &&& 0x80000000) = 0 then auxCtlReg <- 0
            else
                let isRd = (int txBuf.[0] &&& 0xF0) = 0x90
                let addr = ((int txBuf.[0] &&& 0x0F) <<< 16) ||| (int txBuf.[1] <<< 8) ||| int txBuf.[2]
                let n = int txBuf.[3] + 1
                for i = 0 to 19 do pendingReply.[i] <- 0uy
                if isRd then
                    let mutable ok = true
                    pendingReply.[0] <- 0uy
                    for i = 0 to n - 1 do
                        let b = handleRead activePort (addr + i)
                        if b < 0 then ok <- false
                        else pendingReply.[i + 1] <- byte b
                    if ok then auxCtlReg <- 0x40000000 ||| ((n + 1) <<< 20)
                    else
                        pendingReply.[0] <- 0x10uy
                        auxCtlReg <- 0x40000000 ||| (1 <<< 20)
                else
                    let mutable ok = true
                    for i = 0 to n - 1 do
                        if not (handleWrite activePort (addr + i) (int txBuf.[4 + i])) then ok <- false
                    pendingReply.[0] <- if ok then 0uy else 0x10uy
                    auxCtlReg <- 0x40000000 ||| (1 <<< 20)
    let gpuRead1 port addr =
        activePort <- port
        let struct (ok, b0, _, _, _) = edpAuxDpcdRead4 port addr 1 dRead dWrite noDelay
        if ok then b0 else -1
    let gpuWrite1 port addr v =
        activePort <- port
        edpAuxDpcdWrite2 port addr v 0 1 dRead dWrite noDelay
    let gpuRead4 port addr n =
        activePort <- port
        edpAuxDpcdRead4 port addr n dRead dWrite noDelay
    let gpuWrite2 port addr b0 b1 n =
        activePort <- port
        edpAuxDpcdWrite2 port addr b0 b1 n dRead dWrite noDelay
    let dpRead1 port addr = handleRead port addr
    let dpWrite1 port addr v = handleWrite port addr v
    let mutable bReady = 0
    let mutable bPort = 0
    let mutable bLsb = 0
    let mutable bEn = 0
    let mutable bFreqCap = 0
    let mutable bVbCap = 0
    let mutable bFreqSet = 0
    let mutable bPwmPn = 0
    let mutable bPct = -1
    let mutable vbtHz = 0
    let clearBlc () =
        bReady <- 0; bPort <- 0; bLsb <- 0; bEn <- 0
        bFreqCap <- 0; bVbCap <- 0; bFreqSet <- 0; bPwmPn <- 0
        bPct <- -1; vbtHz <- 0
    let runSetFreqCase isGpu port pn freqSet setup =
        resetState (); clearBlc ()
        setup ()
        bFreqSet <- 0x77; bPwmPn <- 0x09
        let err =
            if isGpu then edpAuxBlcProgramFreq port pn freqSet gpuRead1 gpuWrite1
            else edpAuxBlcProgramFreq port pn freqSet dpRead1 dpWrite1
        if err <> 0 then
            bFreqSet <- 0; bPwmPn <- 0
        else
            bFreqSet <- freqSet &&& 0xFF; bPwmPn <- pn
        let ret = if err = 0 then 1 else 0
        (ret, err, dpcd.[key port 0x724], dpcd.[key port 0x728], dpcd.[key port 0x721],
         wr724, wr728, wr721, bFreqSet, bPwmPn, lastPort, totalRd, totalWr)
    let assertParity port pn freqSet setup expectRet expectErr expect724 expect728 expect721 expectWr724 expectWr728 expectWr721 =
        let (gr, ge, g24, g28, g21, gw24, gw28, gw21, gfs, gpn, glp, _, _) =
            runSetFreqCase true port pn freqSet setup
        let (dr, de, d24, d28, d21, dw24, dw28, dw21, dfs, dpn, dlp, _, _) =
            runSetFreqCase false port pn freqSet setup
        let expectFs = if expectRet = 1 then (freqSet &&& 0xFF) else 0
        let expectPn = if expectRet = 1 then pn else 0
        (gr, ge, g24, g28, g21, gw24, gw28, gw21, gfs, gpn, glp) =
            (dr, de, d24, d28, d21, dw24, dw28, dw21, dfs, dpn, dlp) &&
        gr = expectRet && ge = expectErr &&
        g24 = expect724 && g28 = expect728 && g21 = expect721 &&
        gw24 = expectWr724 && gw28 = expectWr728 && gw21 = expectWr721 &&
        gfs = expectFs && gpn = expectPn &&
        (expectErr = 6 || glp = port)

    // 1a. Pre-read 0x724 NACK -> err=1, zero writes, state cleared.
    let ok1a = assertParity 0 16 2 (fun () -> failAddr <- 0x724; failReadOnly <- true) 0 1 0x0C 0x05 0x02 0 0 0
    // 1b. Pre-read 0x728 NACK -> err=1, zero writes, state cleared.
    let ok1b = assertParity 0 16 2 (fun () -> failAddr <- 0x728; failReadOnly <- true) 0 1 0x0C 0x05 0x02 0 0 0
    // 1c. 0x724 write NACK -> err=2, zero rollback writes, state cleared.
    let ok1c = assertParity 0 16 2 (fun () -> failAddr <- 0x724; failWriteOnly <- true) 0 2 0x0C 0x05 0x02 0 0 0
    // 1d. 0x724 readback clamp mismatch (0x0A vs 0x10) -> err=3, rolls back 0x724 to 0x0C.
    let ok1d = assertParity 0 16 2 (fun () -> clamp724Val <- 0x0A; clamp724Once <- true) 0 3 0x0C 0x05 0x02 2 0 0
    // 1e. 0x724 readback AUX NACK -> err=3, rolls back 0x724 to 0x0C.
    let ok1e = assertParity 0 16 2 (fun () -> failNthReadAddr <- 0x724; failNthReadSkip <- 1) 0 3 0x0C 0x05 0x02 2 0 0
    // 1f. 0x728 write NACK -> err=4, rolls back 0x724 to 0x0C.
    let ok1f = assertParity 0 16 2 (fun () -> failAddr <- 0x728; failWriteOnly <- true) 0 4 0x0C 0x05 0x02 2 0 0
    // 1g. 0x721 write NACK -> err=5, rolls back BOTH 0x728 and 0x724.
    let ok1g = assertParity 0 16 2 (fun () -> failAddr <- 0x721; failWriteOnly <- true) 0 5 0x0C 0x05 0x02 2 2 0
    // 1h. 0x721 read NACK -> err=5, rolls back BOTH 0x728 and 0x724.
    let ok1h = assertParity 0 16 2 (fun () -> failAddr <- 0x721; failReadOnly <- true) 0 5 0x0C 0x05 0x02 2 2 0
    // 1i. 0x721 already has bit 3 set (0x0A) -> err=0, skips 0x721 write.
    let ok1i = assertParity 0 16 2 (fun () -> dpcd.[key 0 0x721] <- 0x0A) 1 0 16 2 0x0A 1 1 0
    // 1j. Full success (0x721=0x02 -> 0x0A) -> err=0, state updated.
    let ok1j = assertParity 0 16 2 (fun () -> ()) 1 0 16 2 0x0A 1 1 1
    // 1k. Invalid pn/freqSet -> err=6, zero reads/writes.
    let ok1k =
        let chkBad pn f =
            let g = runSetFreqCase true 0 pn f (fun () -> ())
            let d = runSetFreqCase false 0 pn f (fun () -> ())
            let (_, e, _, _, _, _, _, _, _, _, _, rd, wr) = g
            g = d && e = 6 && rd = 0 && wr = 0
        chkBad -1 2 && chkBad 17 2 && chkBad 16 0 && chkBad 16 256
    // 1l. Non-zero port (port = 1) programs port 1 DPCD and leaves port 0 untouched.
    let ok1l =
        let pOk = assertParity 1 16 2 (fun () -> dpcd.[key 0 0x724] <- 0x0B; dpcd.[key 0 0x728] <- 0x07) 1 0 16 2 0x0A 1 1 1
        pOk && dpcd.[key 0 0x724] = 0x0B && dpcd.[key 0 0x728] = 0x07 && dpcd.[key 0 0x721] = 0x02

    let setFreqParityOk =
        ok1a && ok1b && ok1c && ok1d && ok1e && ok1f &&
        ok1g && ok1h && ok1i && ok1j && ok1k && ok1l

    // --- 2. gpu_intel.fs intelAuxBlcInitEx (port, vblankSync) return status & port ---
    let probeBlc port =
        bReady <- 0; bLsb <- 0; bEn <- 0; bFreqCap <- 0; bVbCap <- 0; bFreqSet <- 0; bPwmPn <- 0
        let struct (ok, c1, c2, c3, c4) = gpuRead4 port edpDpcdGeneralCap1 4
        if not ok then 0
        else
            let struct (auxSet, auxEn, lsb, _) = edpAuxBlcDecodeCaps c1 c2 c3 c4
            let struct (fCap, _, vbCap, _, _, _) = edpAuxBlcDecodeFlags c1 c2
            bFreqCap <- if fCap then 1 else 0
            bVbCap <- if vbCap then 1 else 0
            if not auxSet then 0
            else
                bPort <- port; bLsb <- (if lsb then 1 else 0); bEn <- (if auxEn then 1 else 0)
                bReady <- 1; 1
    let setFreqGpu targetHz =
        if bReady = 0 || bFreqCap = 0 || targetHz <= 0 then 0
        else
            let struct (okPn, rMin, rMax, _, _) = gpuRead4 bPort edpDpcdPwmgenBitCountCapMin 2
            let struct (pnOk, pnMin, pnMax) =
                if okPn then edpAuxBlcDecodePwmgenRange rMin rMax else struct (false, 0, 0)
            if not pnOk then 0
            else
                let struct (okLo, l0, l1, l2, _) = gpuRead4 bPort edpDpcdBacklightFreqCapMinMsb 3
                let struct (okHi, h0, h1, h2, _) = gpuRead4 bPort edpDpcdBacklightFreqCapMaxMsb 3
                let capMin = if okLo then edpAuxBlcDecodeFreqCap l0 l1 l2 else -1
                let capMax = if okHi then edpAuxBlcDecodeFreqCap h0 h1 h2 else -1
                if capMin < 0 || capMax < 0 then 0
                else
                    let struct (fitOk, pn, f) = edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMin capMax
                    let encF = if fitOk then edpAuxBlcEncodeFreqSet f else -1
                    if encF < 0 then 0
                    elif edpAuxBlcProgramFreq bPort pn f gpuRead1 gpuWrite1 <> 0 then
                        bFreqSet <- 0; bPwmPn <- 0; 0
                    else bFreqSet <- encF; bPwmPn <- pn; 1
    let enableExGpu enable freqAuxEn vblankSync =
        if bReady = 0 then 0
        else
            let wantFreq = freqAuxEn && bFreqCap = 1
            let wantVb = vblankSync && bVbCap = 1
            let modeOk =
                if not enable then true
                else
                    let struct (okM, c721, _, _, _) = gpuRead4 bPort edpDpcdBacklightModeSet 1
                    if not okM then false
                    else
                        let nm = edpAuxBlcModeValEx c721 true wantFreq false
                        if nm < 0 then false
                        elif nm = (c721 &&& 0xFF) then true
                        else gpuWrite2 bPort edpDpcdBacklightModeSet nm 0 1
            if not modeOk then 0
            elif bEn = 0 then 1
            else
                let struct (okC, c720, _, _, _) = gpuRead4 bPort edpDpcdDisplayControl 1
                if not okC then 0
                else
                    let nc = edpAuxBlcDisplayCtlValEx c720 enable wantVb
                    if nc < 0 then 0
                    elif nc = (c720 &&& 0xFF) then 1
                    elif gpuWrite2 bPort edpDpcdDisplayControl nc 0 1 then 1
                    else 0
    // Mirrors updated gpu_intel.fs intelAuxBlcInitEx (port: int) (vblankSync: bool) : int.
    let intelAuxBlcInitEx port vblankSync =
        if probeBlc port = 1 then
            let struct (okM, c721, _, _, _) = gpuRead4 bPort edpDpcdBacklightModeSet 1
            let curMode = if okM then c721 else -1
            let struct (okC, c720, _, _, _) =
                if bEn = 1 then gpuRead4 bPort edpDpcdDisplayControl 1
                else struct (true, edpBlcEnable, 0, 0, 0)
            let alreadyDpcd = okM && (c721 &&& edpBlcModeMask) = edpBlcModeDpcd
            let alreadyOn = okC && (bEn = 0 || (c720 &&& edpBlcEnable) <> 0)
            let wantVb = vblankSync && bVbCap = 1
            let pct =
                if alreadyDpcd && alreadyOn then
                    let lsb = bLsb = 1
                    let nB = if lsb then 2 else 1
                    let struct (ok, msb, lo, _, _) = gpuRead4 bPort edpDpcdBacklightBrightnessMsb nB
                    if not ok then -1 else edpAuxBlcPctFromLevel (edpAuxBlcDecodeBrightness msb lo lsb) lsb
                else -1
            if alreadyDpcd && alreadyOn && pct >= 0 then
                bPct <- pct; 1
            else
                let freqOk =
                    if bFreqCap = 1 && vbtHz > 0 then setFreqGpu vbtHz = 1
                    else false
                let lsb = bLsb = 1
                let lv = edpAuxBlcLevelFromPct 100 lsb
                let struct (msb, lo, nB) = edpAuxBlcEncodeBrightness lv lsb
                if gpuWrite2 bPort edpDpcdBacklightBrightnessMsb msb lo nB then
                    bPct <- 100
                    enableExGpu true freqOk wantVb
                else 0
        else 0

    // 2a. Probe failure returns 0.
    resetState (); clearBlc (); failAddr <- edpDpcdGeneralCap1; failReadOnly <- true
    let ok2a = intelAuxBlcInitEx 0 false = 0 && bReady = 0
    // 2b. Port parameterization: port 0 fails cap read, port 1 succeeds and sets bPort = 1.
    resetState (); clearBlc ()
    dpcd.[key 0 0x701] <- 0x00 // unsupported on port 0
    let ok2b =
        intelAuxBlcInitEx 0 false = 0 &&
        intelAuxBlcInitEx 1 false = 1 && bPort = 1 &&
        dpcd.[key 1 0x720] = 0x01 && dpcd.[key 0 0x720] = 0x00
    // 2c. alreadyDpcd && alreadyOn && pct >= 0 returns 1 with zero writes.
    resetState (); clearBlc ()
    dpcd.[key 0 0x720] <- 0x01; dpcd.[key 0 0x721] <- 0x02; dpcd.[key 0 0x722] <- 0x80
    let ok2c =
        intelAuxBlcInitEx 0 true = 1 && bPct = 50 &&
        wr720 = 0 && wr721 = 0 && wr722 = 0 && wr724 = 0 && wr728 = 0
    // 2d. setPct failure returns 0.
    resetState (); clearBlc (); failAddr <- edpDpcdBacklightBrightnessMsb; failWriteOnly <- true
    let ok2d = intelAuxBlcInitEx 0 false = 0
    // 2e. enableEx failure (0x721 write NACK) propagates 0.
    resetState (); clearBlc ()
    dpcd.[key 0 0x721] <- 0x00; failAddr <- edpDpcdBacklightModeSet; failWriteOnly <- true
    let ok2e = intelAuxBlcInitEx 0 false = 0
    // 2f. enableEx failure (0x720 write NACK) propagates 0.
    resetState (); clearBlc ()
    failAddr <- edpDpcdDisplayControl; failWriteOnly <- true
    let ok2f = intelAuxBlcInitEx 0 false = 0
    // 2g. SetFreq readback mismatch fallback rolls back 0x724, clears 0x721[3], turns BL on, returns 1.
    resetState (); clearBlc (); vbtHz <- 200
    dpcd.[key 0 0x721] <- 0x0A
    clamp724Val <- 0x0A; clamp724Once <- true
    let ok2g =
        intelAuxBlcInitEx 0 true = 1 &&
        dpcd.[key 0 0x724] = 0x0C && dpcd.[key 0 0x728] = 0x05 &&
        dpcd.[key 0 0x721] = 0x02 && dpcd.[key 0 0x720] = 0x81 && dpcd.[key 0 0x722] = 0xFF &&
        wr724 = 2 && wr728 = 0 && bFreqSet = 0 && bPwmPn = 0

    let initExOk = ok2a && ok2b && ok2c && ok2d && ok2e && ok2f && ok2g
    setFreqParityOk && initExOk

// Wave 22:
//  1. Mock-AUX regression for edpAuxXfer reply-byte-before-minRx check:
//     - 1-byte native (0x10) and I2C (0x40) read NACK fail in exactly 1 attempt
//       (no 5-try retry, no 400/500 us delay) on port 0 and port 1.
//     - 1-byte native (0x20) and I2C (0x80) read DEFER retry with 500 us delay
//       (including >5 retries to prove DEFER is not capped at 5 tries, and
//       exhaustion at 32 tries).
//     - 1-byte short ACK (0x00 with minRx=2) and 0-byte replies still retry
//       5 times with 400 us delay as transport errors.
//     - 1-byte native write NACK fails in exactly 1 attempt.
//  2. Mock-AUX regression for edpAuxBlcProgramFreq err=5 handling:
//     - 0x721 read NACK (1 byte, 0x10) returns err=5 in 1 read attempt on 0x721
//       and rolls back 0x728 and 0x724.
//     - 0x721 write NACK (1 byte, 0x10) returns err=5 in 1 write attempt on 0x721
//       and rolls back 0x728 and 0x724.
//     - 0x721 read DEFER (2x 0x20) then ACK succeeds in 3 read attempts on 0x721.
//     - Mapped error-log dispatch covers err=1..5 without silent fallthrough.
let checkGen9Wave22 () =
    let mutable activePort = 0
    let mutable auxCtlReg = 0
    let mutable attempts = 0
    let mutable delay400 = 0
    let mutable delay500 = 0
    let mutable lastAddr = -1
    let mutable lastIsRd = false
    let txBuf = Array.zeroCreate<byte> 20
    let pendingReply = Array.zeroCreate<byte> 20
    let mutable responder : bool -> int -> int -> unit = fun _ _ _ -> ()
    let auxCtlOf port = 0x64010 + port * 0x100
    let auxDataOf port = 0x64014 + port * 0x100
    let resetCounters port fn =
        activePort <- port
        auxCtlReg <- 0
        attempts <- 0
        delay400 <- 0
        delay500 <- 0
        lastAddr <- -1
        lastIsRd <- false
        for i = 0 to 19 do txBuf.[i] <- 0uy; pendingReply.[i] <- 0uy
        responder <- fn
    let dDelay us =
        if us = 400 then delay400 <- delay400 + 1
        elif us = 500 then delay500 <- delay500 + 1
    let dRead r =
        let ctl = auxCtlOf activePort
        let data = auxDataOf activePort
        if r = ctl then auxCtlReg
        elif r >= data && r < data + 20 then
            let off = r - data
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let dWrite r v =
        let ctl = auxCtlOf activePort
        let data = auxDataOf activePort
        if r >= data && r < data + 20 then
            let off = r - data
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = ctl then
            if (v &&& 0x80000000) = 0 then auxCtlReg <- 0
            else
                attempts <- attempts + 1
                let isRd = (int txBuf.[0] &&& 0xF0) = 0x90
                let addr = ((int txBuf.[0] &&& 0x0F) <<< 16) ||| (int txBuf.[1] <<< 8) ||| int txBuf.[2]
                let n = int txBuf.[3] + 1
                lastAddr <- addr
                lastIsRd <- isRd
                for i = 0 to 19 do pendingReply.[i] <- 0uy
                responder isRd addr n
    let setReply len code b0 =
        pendingReply.[0] <- byte code
        if len >= 2 then pendingReply.[1] <- byte b0
        auxCtlReg <- 0x40000000 ||| (len <<< 20)

    // 1a. 1-byte native read NACK (0x10) on port 0 fails in 1 attempt.
    resetCounters 0 (fun _ _ _ -> setReply 1 0x10 0)
    let struct (ok1a, _, _, _, _) = edpAuxDpcdRead4 0 0x721 1 dRead dWrite dDelay
    let c1a = (not ok1a) && attempts = 1 && delay400 = 0 && delay500 = 0 && lastAddr = 0x721 && lastIsRd

    // 1b. 1-byte I2C read NACK (0x40) fails in 1 attempt.
    resetCounters 0 (fun _ _ _ -> setReply 1 0x40 0)
    let struct (ok1b, _, _, _, _) = edpAuxDpcdRead4 0 0x724 1 dRead dWrite dDelay
    let c1b = (not ok1b) && attempts = 1 && delay400 = 0 && delay500 = 0

    // 1c. 1-byte native read NACK (0x10) on port 1 fails in 1 attempt.
    resetCounters 1 (fun _ _ _ -> setReply 1 0x10 0)
    let struct (ok1c, _, _, _, _) = edpAuxDpcdRead4 1 0x728 1 dRead dWrite dDelay
    let c1c = (not ok1c) && attempts = 1 && delay400 = 0 && delay500 = 0

    // 1d. 1-byte native read DEFER (0x20) x2 then ACK (0x00) succeeds in 3 attempts.
    resetCounters 0 (fun _ _ _ ->
        if attempts <= 2 then setReply 1 0x20 0
        else setReply 2 0x00 0x5A)
    let struct (ok1d, b1d, _, _, _) = edpAuxDpcdRead4 0 0x721 1 dRead dWrite dDelay
    let c1d = ok1d && b1d = 0x5A && attempts = 3 && delay500 = 2 && delay400 = 0

    // 1e. 1-byte I2C read DEFER (0x80) x1 then ACK (0x00) succeeds in 2 attempts.
    resetCounters 0 (fun _ _ _ ->
        if attempts = 1 then setReply 1 0x80 0
        else setReply 2 0x00 0xA5)
    let struct (ok1e, b1e, _, _, _) = edpAuxDpcdRead4 0 0x721 1 dRead dWrite dDelay
    let c1e = ok1e && b1e = 0xA5 && attempts = 2 && delay500 = 1 && delay400 = 0

    // 1f. 1-byte native read DEFER x6 then ACK succeeds in 7 attempts (>5 transport-err cap).
    resetCounters 0 (fun _ _ _ ->
        if attempts <= 6 then setReply 1 0x20 0
        else setReply 2 0x00 0x3C)
    let struct (ok1f, b1f, _, _, _) = edpAuxDpcdRead4 0 0x721 1 dRead dWrite dDelay
    let c1f = ok1f && b1f = 0x3C && attempts = 7 && delay500 = 6 && delay400 = 0

    // 1g. Persistent 1-byte native read DEFER exhausts 32 retries.
    resetCounters 0 (fun _ _ _ -> setReply 1 0x20 0)
    let struct (ok1g, _, _, _, _) = edpAuxDpcdRead4 0 0x721 1 dRead dWrite dDelay
    let c1g = (not ok1g) && attempts = 32 && delay500 = 32 && delay400 = 0

    // 1h. 1-byte short ACK (0x00 with minRx=2) still retries 5 times with 400 us delay.
    resetCounters 0 (fun _ _ _ -> setReply 1 0x00 0)
    let struct (ok1h, _, _, _, _) = edpAuxDpcdRead4 0 0x721 1 dRead dWrite dDelay
    let c1h = (not ok1h) && attempts = 5 && delay400 = 5 && delay500 = 0

    // 1i. 0-byte reply (rxLen=0) still retries 5 times with 400 us delay.
    resetCounters 0 (fun _ _ _ -> setReply 0 0x00 0)
    let struct (ok1i, _, _, _, _) = edpAuxDpcdRead4 0 0x721 1 dRead dWrite dDelay
    let c1i = (not ok1i) && attempts = 5 && delay400 = 5 && delay500 = 0

    // 1j. 1-byte native write NACK (0x10) fails in 1 attempt.
    resetCounters 0 (fun _ _ _ -> setReply 1 0x10 0)
    let ok1j = edpAuxDpcdWrite2 0 0x721 0x0A 0 1 dRead dWrite dDelay
    let c1j = (not ok1j) && attempts = 1 && delay400 = 0 && delay500 = 0 && not lastIsRd

    // 2. edpAuxBlcProgramFreq err=5 handling over mock AUX with per-address attempt counts.
    let dpcd = System.Collections.Generic.Dictionary<int, int>()
    let mutable rd721Tries = 0
    let mutable wr721Tries = 0
    let mutable wr724Count = 0
    let mutable wr728Count = 0
    let mutable nack721Rd = false
    let mutable nack721Wr = false
    let mutable defer721RdCount = 0
    let initDpcd () =
        dpcd.Clear()
        dpcd.[0x721] <- 0x02; dpcd.[0x724] <- 0x0C; dpcd.[0x728] <- 0x05
        rd721Tries <- 0; wr721Tries <- 0; wr724Count <- 0; wr728Count <- 0
        nack721Rd <- false; nack721Wr <- false; defer721RdCount <- 0
    let dpcdResponder isRd addr _ =
        if isRd then
            if addr = 0x721 then rd721Tries <- rd721Tries + 1
            if addr = 0x721 && nack721Rd then
                setReply 1 0x10 0
            elif addr = 0x721 && defer721RdCount > 0 then
                defer721RdCount <- defer721RdCount - 1
                setReply 1 0x20 0
            else
                setReply 2 0x00 (if dpcd.ContainsKey addr then dpcd.[addr] else 0)
        else
            if addr = 0x721 then wr721Tries <- wr721Tries + 1
            if addr = 0x721 && nack721Wr then
                setReply 1 0x10 0
            else
                let v = int txBuf.[4]
                dpcd.[addr] <- v
                if addr = 0x724 then wr724Count <- wr724Count + 1
                elif addr = 0x728 then wr728Count <- wr728Count + 1
                setReply 1 0x00 0
    let auxRead1 port addr =
        activePort <- port
        let struct (ok, b0, _, _, _) = edpAuxDpcdRead4 port addr 1 dRead dWrite dDelay
        if ok then b0 else -1
    let auxWrite1 port addr v =
        activePort <- port
        edpAuxDpcdWrite2 port addr v 0 1 dRead dWrite dDelay

    // 2a. 0x721 read NACK -> err=5, exactly 1 read attempt on 0x721, 0x728 and 0x724 rolled back.
    resetCounters 0 dpcdResponder; initDpcd (); nack721Rd <- true
    let err2a = edpAuxBlcProgramFreq 0 16 2 auxRead1 auxWrite1
    let c2a =
        err2a = 5 && rd721Tries = 1 && wr721Tries = 0 &&
        wr724Count = 2 && wr728Count = 2 &&
        dpcd.[0x724] = 0x0C && dpcd.[0x728] = 0x05 && dpcd.[0x721] = 0x02 &&
        delay400 = 0 && delay500 = 0

    // 2b. 0x721 write NACK -> err=5, exactly 1 write attempt on 0x721, 0x728 and 0x724 rolled back.
    resetCounters 0 dpcdResponder; initDpcd (); nack721Wr <- true
    let err2b = edpAuxBlcProgramFreq 0 16 2 auxRead1 auxWrite1
    let c2b =
        err2b = 5 && rd721Tries = 1 && wr721Tries = 1 &&
        wr724Count = 2 && wr728Count = 2 &&
        dpcd.[0x724] = 0x0C && dpcd.[0x728] = 0x05 && dpcd.[0x721] = 0x02 &&
        delay400 = 0 && delay500 = 0

    // 2c. 0x721 read DEFER x2 then ACK -> err=0, 3 read attempts on 0x721, writes complete.
    resetCounters 0 dpcdResponder; initDpcd (); defer721RdCount <- 2
    let err2c = edpAuxBlcProgramFreq 0 16 2 auxRead1 auxWrite1
    let c2c =
        err2c = 0 && rd721Tries = 3 && wr721Tries = 1 &&
        wr724Count = 1 && wr728Count = 1 &&
        dpcd.[0x724] = 16 && dpcd.[0x728] = 2 && dpcd.[0x721] = 0x0A &&
        delay500 = 2 && delay400 = 0

    c1a && c1b && c1c && c1d && c1e && c1f && c1g && c1h && c1i && c1j &&
    c2a && c2b && c2c

// Wave 23:
//  1. Exhaustive direct check of shared pure IntelScanout.dpAuxClassifyReply
//     for all 256 reply bytes (0x00..0xFF) plus out-of-range values (-1, 0x100,
//     0x120, 0x180) across rxLen < minRx, rxLen = minRx, and rxLen > minRx.
//  2. Mock-AUX parity between real edpAuxXfer (via edpAuxDpcdRead4 /
//     edpAuxDpcdWrite2) and mirrored intel_dpaux.fs mdAuxRaw / mdAuxXferMin /
//     mdAuxXfer / mdDpcdRead / mdDpcdWrite (calling real dpAuxClassifyReply):
//     - Every reply byte 0x00..0xFF for:
//         a) 1-byte read (minRx=2) with rxLen=1 (short-ACK / DEFER / NACK-or-err)
//         b) 1-byte read (minRx=2) with rxLen=2 (ACK / DEFER / NACK-or-err)
//         c) 1-byte write (minRx=1) with rxLen=1 (ACK / DEFER / NACK-or-err)
//     - DEFER recovery >5 tries (0x20, 0x80, mixed 0x20/0x80) and 32-try cap.
//     - Multi-byte read short-ACK (rxLen=4, minRx=5) vs full ACK (rxLen=5).
//     - Transport errors (rxLen=0, rxLen=21, auxTimeout, auxRxErr).
//     - Exact match on ok, payload, attempts, delay400, delay500, and mdAuxErrors.
let checkGen9Wave23 () =
    // 1. Direct dpAuxClassifyReply check.
    let mutable directOk =
        dpAuxNativeReplyAck = 0x00 &&
        dpAuxNativeReplyNack = 0x10 &&
        dpAuxNativeReplyDefer = 0x20 &&
        dpAuxI2cReplyAck = 0x00 &&
        dpAuxI2cReplyNack = 0x40 &&
        dpAuxI2cReplyDefer = 0x80 &&
        dpAuxReplyAck <> dpAuxReplyDefer &&
        dpAuxReplyAck <> dpAuxReplyNackOrErr &&
        dpAuxReplyAck <> dpAuxReplyShortAck &&
        dpAuxReplyDefer <> dpAuxReplyNackOrErr &&
        dpAuxReplyDefer <> dpAuxReplyShortAck &&
        dpAuxReplyNackOrErr <> dpAuxReplyShortAck
    for code = 0 to 255 do
        for minRx in [1; 2; 5; 17] do
            for rxLen in [1; minRx - 1; minRx; minRx + 1] do
                if rxLen >= 1 then
                    let expected =
                        if code = 0x20 || code = 0x80 then dpAuxReplyDefer
                        elif code <> 0x00 then dpAuxReplyNackOrErr
                        elif rxLen < minRx then dpAuxReplyShortAck
                        else dpAuxReplyAck
                    if dpAuxClassifyReply code rxLen minRx <> expected then
                        directOk <- false
    for bad in [-1; -0x20; 0x100; 0x120; 0x180] do
        if dpAuxClassifyReply bad 2 2 <> dpAuxReplyNackOrErr then directOk <- false
        if dpAuxClassifyReply bad 1 2 <> dpAuxReplyNackOrErr then directOk <- false

    // 2. Shared mock AUX controller.
    let mutable activePort = 0
    let mutable auxCtlReg = 0
    let mutable attempts = 0
    let mutable delay400 = 0
    let mutable delay500 = 0
    let mutable mdAuxErrors = 0
    let txBuf = Array.zeroCreate<byte> 20
    let pendingReply = Array.zeroCreate<byte> 20
    let mdTx = Array.zeroCreate<int> 20
    let mdRx = Array.zeroCreate<int> 20
    let mutable responder : unit -> unit = fun () -> ()
    let auxCtlOf port = 0x64010 + port * 0x100
    let auxDataOf port = 0x64014 + port * 0x100
    let reset port fn =
        activePort <- port
        auxCtlReg <- 0
        attempts <- 0
        delay400 <- 0
        delay500 <- 0
        for i = 0 to 19 do
            txBuf.[i] <- 0uy
            pendingReply.[i] <- 0uy
            mdTx.[i] <- 0
            mdRx.[i] <- 0
        responder <- fn
    let dDelay us =
        if us = 400 then delay400 <- delay400 + 1
        elif us = 500 then delay500 <- delay500 + 1
    let dRead r =
        let ctl = auxCtlOf activePort
        let data = auxDataOf activePort
        if r = ctl then auxCtlReg
        elif r >= data && r < data + 20 then
            let off = r - data
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let dWrite r v =
        let ctl = auxCtlOf activePort
        let data = auxDataOf activePort
        if r >= data && r < data + 20 then
            let off = r - data
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = ctl then
            if (v &&& 0x80000000) = 0 then auxCtlReg <- 0
            else
                attempts <- attempts + 1
                for i = 0 to 19 do pendingReply.[i] <- 0uy
                responder ()
    let setStatusReply stFlags len code b0 =
        pendingReply.[0] <- byte code
        if len >= 2 then pendingReply.[1] <- byte b0
        auxCtlReg <- stFlags ||| ((len &&& 0x1F) <<< 20)
    let setReply len code b0 = setStatusReply 0x40000000 len code b0

    // Mirror of drivers/graphics/intel/intel_dpaux.fs (mdAuxRaw / mdAuxXferMin / mdAuxXfer / mdDpcdRead / mdDpcdWrite).
    let auxSendBusy = 1 <<< 31
    let auxDone = 1 <<< 30
    let auxTimeout = 1 <<< 28
    let auxRxError = 1 <<< 25
    let mdAuxCtlVal n =
        auxSendBusy ||| auxDone ||| auxTimeout ||| (3 <<< 26) ||| auxRxError
        ||| (n <<< 20) ||| ((18 - 1) <<< 5) ||| (32 - 1)
    let mdAuxRaw port n =
        let ctl = auxCtlOf port
        if (dRead ctl) &&& auxSendBusy <> 0 then -1
        else
            for w = 0 to 4 do
                let mutable v = 0
                for b = 0 to 3 do
                    let k = w * 4 + b
                    let by = if k < n then mdTx.[k] &&& 0xFF else 0
                    v <- v ||| (by <<< (24 - 8 * b))
                dWrite (auxDataOf port + w * 4) v
            dWrite ctl (mdAuxCtlVal n)
            let mutable polls = 0
            let mutable st = dRead ctl
            while st <> -1 && (st &&& auxSendBusy) <> 0 && polls < 1000 do
                dDelay 10
                st <- dRead ctl
                polls <- polls + 1
            if st = -1 || (st &&& auxSendBusy) <> 0 then -1
            else
                dWrite ctl st
                let len = (st >>> 20) &&& 0x1F
                if (st &&& (auxDone ||| auxTimeout ||| auxRxError)) <> auxDone || len < 1 || len > 20 then -1
                else
                    for i = 0 to len - 1 do
                        let v = dRead (auxDataOf port + (i / 4) * 4)
                        mdRx.[i] <- (v >>> (24 - 8 * (i % 4))) &&& 0xFF
                    len
    let mdAuxHdr req addr len =
        mdTx.[0] <- (req <<< 4) ||| ((addr >>> 16) &&& 0xF)
        mdTx.[1] <- (addr >>> 8) &&& 0xFF
        mdTx.[2] <- addr &&& 0xFF
        mdTx.[3] <- len - 1
    let mdAuxXferMin port n minRx =
        let mutable r = -2
        let mutable tries = 0
        while r = -2 && tries < 32 do
            let len = mdAuxRaw port n
            if len < 0 then
                dDelay 400
                if tries >= 4 then r <- -1
            else
                let cls = dpAuxClassifyReply mdRx.[0] len minRx
                if cls = dpAuxReplyDefer then dDelay 500
                elif cls = dpAuxReplyNackOrErr then r <- -1
                elif cls = dpAuxReplyShortAck then
                    dDelay 400
                    if tries >= 4 then r <- -1
                else r <- len
            tries <- tries + 1
        if r < 0 then
            mdAuxErrors <- mdAuxErrors + 1
            -1
        else r
    let mdAuxXfer port n = mdAuxXferMin port n 1
    let mdDpcdRead port addr len =
        mdAuxHdr 9 addr len
        let r = mdAuxXferMin port 4 (len + 1)
        if r < 0 then -1 else r - 1
    let mdDpcdWrite1 port addr v =
        mdAuxHdr 8 addr 1
        mdTx.[4] <- v
        let r = mdAuxXfer port 5
        if r < 0 then -1 else 1

    let checkParityRead port reqLen fn =
        reset port fn
        let struct (eOk, eB0, _, _, _) = edpAuxDpcdRead4 port 0x721 reqLen dRead dWrite dDelay
        let eAtt, e400, e500 = attempts, delay400, delay500
        let errBefore = mdAuxErrors
        reset port fn
        let mN = mdDpcdRead port 0x721 reqLen
        let mOk = mN >= reqLen
        let mB0 = if mOk then mdRx.[1] else -1
        let mAtt, m400, m500 = attempts, delay400, delay500
        let errDelta = mdAuxErrors - errBefore
        let expectedErr = if eOk then 0 else 1
        eOk = mOk &&
        (if eOk then eB0 = mB0 else mN = -1) &&
        eAtt = mAtt && e400 = m400 && e500 = m500 &&
        errDelta = expectedErr

    let checkParityWrite port fn =
        reset port fn
        let eOk = edpAuxDpcdWrite2 port 0x721 0x0A 0 1 dRead dWrite dDelay
        let eAtt, e400, e500 = attempts, delay400, delay500
        let errBefore = mdAuxErrors
        reset port fn
        let mOk = mdDpcdWrite1 port 0x721 0x0A = 1
        let mAtt, m400, m500 = attempts, delay400, delay500
        let errDelta = mdAuxErrors - errBefore
        let expectedErr = if eOk then 0 else 1
        eOk = mOk && eAtt = mAtt && e400 = m400 && e500 = m500 && errDelta = expectedErr

    // 2a-c. Exhaustive 0x00..0xFF reply-byte parity across edpAuxXfer and mdAuxXferMin.
    let mutable byteParityOk = true
    for code = 0 to 255 do
        let pRd1 = checkParityRead 0 1 (fun () -> setReply 1 code 0x5A)
        let pRd2 = checkParityRead 0 1 (fun () -> setReply 2 code 0x5A)
        let pWr1 = checkParityWrite 0 (fun () -> setReply 1 code 0)
        // Verify exact attempt/delay semantics for key categories.
        let semOk =
            if code = 0x20 || code = 0x80 then
                attempts = 32 && delay500 = 32 && delay400 = 0
            elif code = 0x00 then
                attempts = 1 && delay500 = 0 && delay400 = 0
            else
                attempts = 1 && delay500 = 0 && delay400 = 0
        if not (pRd1 && pRd2 && pWr1 && semOk) then
            byteParityOk <- false

    // 2d. Multi-try DEFER recovery (native 0x20, I2C 0x80, mixed 0x20/0x80 >5 tries).
    let d1 = checkParityRead 0 1 (fun () ->
        if attempts <= 2 then setReply 1 0x20 0 else setReply 2 0x00 0x5A)
    let d2 = checkParityRead 0 1 (fun () ->
        if attempts <= 6 then setReply 1 0x20 0 else setReply 2 0x00 0x3C)
    let d3 = checkParityRead 1 1 (fun () ->
        if attempts <= 6 then setReply 1 0x80 0 else setReply 2 0x00 0xA5)
    let d4 = checkParityRead 0 1 (fun () ->
        if attempts <= 7 then
            setReply 1 (if attempts % 2 = 0 then 0x80 else 0x20) 0
        else setReply 2 0x00 0x7E)
    let deferRecOk = d1 && d2 && d3 && d4

    // 2e. Multi-byte short-ACK (rxLen=4 with minRx=5) vs full ACK (rxLen=5).
    let s1 = checkParityRead 0 4 (fun () -> setReply 4 0x00 0x11)
    let s1Cnt = attempts = 5 && delay400 = 5 && delay500 = 0
    let s2 = checkParityRead 0 4 (fun () -> setReply 5 0x00 0x22)
    let s2Cnt = attempts = 1 && delay400 = 0 && delay500 = 0
    let shortOk = s1 && s1Cnt && s2 && s2Cnt

    // 2f. Transport errors (rxLen=0, rxLen=21, auxTimeout, auxRxErr).
    let t1 = checkParityRead 0 1 (fun () -> setReply 0 0x00 0)
    let t1Cnt = attempts = 5 && delay400 = 5 && delay500 = 0
    let t2 = checkParityRead 0 1 (fun () -> setReply 21 0x00 0)
    let t2Cnt = attempts = 5 && delay400 = 5 && delay500 = 0
    let t3 = checkParityRead 0 1 (fun () -> setStatusReply 0x50000000 2 0x00 0)
    let t3Cnt = attempts = 5 && delay400 = 5 && delay500 = 0
    let t4 = checkParityRead 0 1 (fun () -> setStatusReply 0x42000000 2 0x00 0)
    let t4Cnt = attempts = 5 && delay400 = 5 && delay500 = 0
    let xportOk = t1 && t1Cnt && t2 && t2Cnt && t3 && t3Cnt && t4 && t4Cnt

    directOk && byteParityOk && deferRecOk && shortOk && xportOk

// Wave 24:
//  1. Direct exhaustive tests of shared dpAuxDecodeCtlStatus across all
//     message lengths (0..31), missing done, busy, timeout, rxError, and -1.
//  2. Mock-MMIO regression for mdAuxEdidBlock (mirroring drivers/graphics/intel/intel_dpaux.fs
//     using shared dpAuxDecodeCtlStatus & dpAuxClassifyReply) covering clean
//     8-chunk reads, multi-chunk short-ACK / I2C DEFER / native DEFER /
//     transport-error recovery, persistent short-ACK exhaustion, short-ACK
//     after DEFER (tries >= 4), oversized ACK rejection, fail-fast on native
//     (0x10) and I2C (0x40) NACKs, segment 1 (block 2), and offset 128 (block 1).
let checkGen9Wave24 () =
    // 1. Direct dpAuxDecodeCtlStatus checks.
    let ctlConstOk =
        dpAuxCtlSendBusy = (1 <<< 31) &&
        dpAuxCtlDone = (1 <<< 30) &&
        dpAuxCtlTimeout = (1 <<< 28) &&
        dpAuxCtlRxError = (1 <<< 25)
    let mutable decodeOk = ctlConstOk && dpAuxDecodeCtlStatus -1 = -1
    let extraBits = (3 <<< 26) ||| ((18 - 1) <<< 5) ||| (32 - 1)
    for len = 0 to 31 do
        let exp = if len >= 1 && len <= 20 then len else -1
        let okSt = dpAuxCtlDone ||| (len <<< 20)
        if dpAuxDecodeCtlStatus okSt <> exp then decodeOk <- false
        if dpAuxDecodeCtlStatus (okSt ||| extraBits) <> exp then decodeOk <- false
        if dpAuxDecodeCtlStatus (len <<< 20) <> -1 then decodeOk <- false
        if dpAuxDecodeCtlStatus (okSt ||| dpAuxCtlSendBusy) <> -1 then decodeOk <- false
        if dpAuxDecodeCtlStatus (okSt ||| dpAuxCtlTimeout) <> -1 then decodeOk <- false
        if dpAuxDecodeCtlStatus (okSt ||| dpAuxCtlRxError) <> -1 then decodeOk <- false
        if dpAuxDecodeCtlStatus (okSt ||| dpAuxCtlTimeout ||| dpAuxCtlRxError) <> -1 then decodeOk <- false

    // 2. Shared mock AUX MMIO controller.
    let mutable activePort = 0
    let mutable auxCtlReg = 0
    let mutable attempts = 0
    let mutable chunkAttempts = 0
    let mutable curChunkIdx = -1
    let mutable curChunkTry = 0
    let mutable maxChunkSeen = -1
    let mutable stopCount = 0
    let mutable segSeen = -1
    let mutable segTry = 0
    let mutable offsetSeen = -1
    let mutable delay400 = 0
    let mutable delay500 = 0
    let mutable mdAuxErrors = 0
    let txBuf = Array.zeroCreate<byte> 20
    let pendingReply = Array.zeroCreate<byte> 20
    let mdTx = Array.zeroCreate<int> 20
    let mdRx = Array.zeroCreate<int> 20
    let mdEdidMax = 1024
    let mdEdid = Array.zeroCreate<int> (8 * mdEdidMax)
    let edidSrc = Array.zeroCreate<int> 128
    let fillEdidSrc seed =
        edidSrc.[0] <- 0x00
        for i = 1 to 6 do edidSrc.[i] <- 0xFF
        edidSrc.[7] <- 0x00
        let mutable sum = 0
        for i = 0 to 7 do sum <- sum + edidSrc.[i]
        for i = 8 to 126 do
            let v = (seed * 37 + i * 13 + 7) &&& 0xFF
            edidSrc.[i] <- v
            sum <- sum + v
        edidSrc.[127] <- (256 - (sum &&& 0xFF)) &&& 0xFF
    let clearEdidSlot () =
        for i = 0 to mdEdidMax - 1 do mdEdid.[i] <- 0xEE
    let mutable lastTxLen = 0
    let mutable responder : int -> int -> int -> int -> int -> unit = fun _ _ _ _ _ -> ()
    let auxCtlOf port = 0x64010 + port * 0x100
    let auxDataOf port = 0x64014 + port * 0x100
    let resetEdid port seed fn =
        activePort <- port
        auxCtlReg <- 0
        attempts <- 0
        chunkAttempts <- 0
        curChunkIdx <- -1
        curChunkTry <- 0
        maxChunkSeen <- -1
        stopCount <- 0
        segSeen <- -1
        segTry <- 0
        offsetSeen <- -1
        delay400 <- 0
        delay500 <- 0
        mdAuxErrors <- 0
        lastTxLen <- 0
        for i = 0 to 19 do
            txBuf.[i] <- 0uy
            pendingReply.[i] <- 0uy
            mdTx.[i] <- 0
            mdRx.[i] <- 0
        fillEdidSrc seed
        clearEdidSlot ()
        responder <- fn
    let dDelay us =
        if us = 400 then delay400 <- delay400 + 1
        elif us = 500 then delay500 <- delay500 + 1
    let dRead r =
        let ctl = auxCtlOf activePort
        let data = auxDataOf activePort
        if r = ctl then auxCtlReg
        elif r >= data && r < data + 20 then
            let off = r - data
            (int pendingReply.[off] <<< 24) ||| (int pendingReply.[off + 1] <<< 16) |||
            (int pendingReply.[off + 2] <<< 8) ||| int pendingReply.[off + 3]
        else 0
    let setStatusReply stFlags len code =
        for i = 0 to 19 do pendingReply.[i] <- 0uy
        pendingReply.[0] <- byte code
        auxCtlReg <- stFlags ||| ((len &&& 0x1F) <<< 20)
    let setChunkReply stFlags len code chunkIdx =
        for i = 0 to 19 do pendingReply.[i] <- 0uy
        pendingReply.[0] <- byte code
        let payload = if len > 1 then len - 1 else 0
        let copyN = if payload > 16 then 16 else payload
        let baseOff = chunkIdx * 16
        for i = 0 to copyN - 1 do
            if baseOff + i < 128 then
                pendingReply.[1 + i] <- byte edidSrc.[baseOff + i]
        auxCtlReg <- stFlags ||| ((len &&& 0x1F) <<< 20)
    let dWrite r v =
        let ctl = auxCtlOf activePort
        let data = auxDataOf activePort
        if r >= data && r < data + 20 then
            let off = r - data
            txBuf.[off] <- byte ((v >>> 24) &&& 0xFF)
            txBuf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
            txBuf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
            txBuf.[off + 3] <- byte (v &&& 0xFF)
        elif r = ctl then
            if (v &&& dpAuxCtlSendBusy) = 0 then auxCtlReg <- 0
            else
                attempts <- attempts + 1
                lastTxLen <- (v >>> 20) &&& 0x1F
                let t0 = int txBuf.[0]
                let t2 = int txBuf.[2]
                let t3 = int txBuf.[3]
                let t4 = int txBuf.[4]
                if t0 = 0x10 && lastTxLen = 3 && t2 = 0x50 then
                    stopCount <- stopCount + 1
                elif t0 = 0x40 && lastTxLen = 5 && t2 = 0x30 then
                    segSeen <- t4
                    segTry <- segTry + 1
                elif t0 = 0x40 && lastTxLen = 5 && t2 = 0x50 then
                    offsetSeen <- t4
                elif t0 = 0x50 && lastTxLen = 4 && t2 = 0x50 && t3 = 15 then
                    chunkAttempts <- chunkAttempts + 1
                    let nextIdx = if curChunkIdx < 0 then 0 else curChunkIdx
                    let idx =
                        if attempts > 0 && curChunkTry = 0 then nextIdx
                        else curChunkIdx
                    curChunkIdx <- idx
                    if curChunkIdx > maxChunkSeen then maxChunkSeen <- curChunkIdx
                    curChunkTry <- curChunkTry + 1
                responder t0 lastTxLen t2 t3 t4

    // Mirror of drivers/graphics/intel/intel_dpaux.fs using shared dpAuxDecodeCtlStatus & dpAuxClassifyReply.
    let mdAuxCtlVal n =
        dpAuxCtlSendBusy ||| dpAuxCtlDone ||| dpAuxCtlTimeout ||| (3 <<< 26) ||| dpAuxCtlRxError
        ||| (n <<< 20) ||| ((18 - 1) <<< 5) ||| (32 - 1)
    let mdAuxRaw port n =
        let ctl = auxCtlOf port
        if (dRead ctl) &&& dpAuxCtlSendBusy <> 0 then -1
        else
            for w = 0 to 4 do
                let mutable v = 0
                for b = 0 to 3 do
                    let k = w * 4 + b
                    let by = if k < n then mdTx.[k] &&& 0xFF else 0
                    v <- v ||| (by <<< (24 - 8 * b))
                dWrite (auxDataOf port + w * 4) v
            dWrite ctl (mdAuxCtlVal n)
            let mutable polls = 0
            let mutable st = dRead ctl
            while st <> -1 && (st &&& dpAuxCtlSendBusy) <> 0 && polls < 1000 do
                dDelay 10
                st <- dRead ctl
                polls <- polls + 1
            if st = -1 || (st &&& dpAuxCtlSendBusy) <> 0 then -1
            else
                dWrite ctl st
                let len = dpAuxDecodeCtlStatus st
                if len < 0 then -1
                else
                    for i = 0 to len - 1 do
                        let v = dRead (auxDataOf port + (i / 4) * 4)
                        mdRx.[i] <- (v >>> (24 - 8 * (i % 4))) &&& 0xFF
                    len
    let mdAuxHdr req addr len =
        mdTx.[0] <- (req <<< 4) ||| ((addr >>> 16) &&& 0xF)
        mdTx.[1] <- (addr >>> 8) &&& 0xFF
        mdTx.[2] <- addr &&& 0xFF
        mdTx.[3] <- len - 1
    let mdAuxXferMin port n minRx =
        let mutable r = -2
        let mutable tries = 0
        while r = -2 && tries < 32 do
            let len = mdAuxRaw port n
            if len < 0 then
                dDelay 400
                if tries >= 4 then r <- -1
            else
                let cls = dpAuxClassifyReply mdRx.[0] len minRx
                if cls = dpAuxReplyDefer then dDelay 500
                elif cls = dpAuxReplyNackOrErr then r <- -1
                elif cls = dpAuxReplyShortAck then
                    dDelay 400
                    if tries >= 4 then r <- -1
                else r <- len
            tries <- tries + 1
        if r < 0 then
            mdAuxErrors <- mdAuxErrors + 1
            -1
        else r
    let mdAuxXfer port n = mdAuxXferMin port n 1
    let mdI2cAddrOnly port req addr =
        mdTx.[0] <- req <<< 4
        mdTx.[1] <- 0
        mdTx.[2] <- addr
        mdAuxXfer port 3
    let mdI2cWrite1 port addr v =
        if mdI2cAddrOnly port 4 addr < 0 then -1
        else
            mdAuxHdr 4 addr 1
            mdTx.[4] <- v
            mdAuxXfer port 5
    let mdAuxEdidBlock port slot block =
        let seg = block / 2
        let mutable ok =
            if (seg = 0 || mdI2cWrite1 port 0x30 seg > 0) &&
               mdI2cWrite1 port 0x50 ((block % 2) * 128) > 0 && mdI2cAddrOnly port 5 0x50 > 0 then 1 else 0
        let mutable off = 0
        while ok = 1 && off < 128 do
            mdAuxHdr 5 0x50 16
            let r = mdAuxXferMin port 4 17
            if r <> 17 then ok <- 0
            else
                for i = 0 to 15 do
                    mdEdid.[slot * mdEdidMax + block * 128 + off + i] <- mdRx.[1 + i]
            off <- off + 16
        let _ = mdI2cAddrOnly port 1 0x50
        ok
    let mdEdidAt slot i = mdEdid.[slot * mdEdidMax + i]
    let mdEdidBlockOk slot block =
        let mutable sum = 0
        for i = 0 to 127 do
            sum <- sum + mdEdidAt slot (block * 128 + i)
        let mutable hdr = true
        if block = 0 then
            hdr <- mdEdidAt slot 0 = 0 && mdEdidAt slot 7 = 0
            for j = 1 to 6 do
                if mdEdidAt slot j <> 255 then hdr <- false
        (sum &&& 0xFF) = 0 && hdr
    let blockMatches block =
        let mutable m = true
        for i = 0 to 127 do
            if mdEdidAt 0 (block * 128 + i) <> edidSrc.[i] then m <- false
        m
    let rangeUntouched block fromOff =
        let mutable u = true
        for i = fromOff to 127 do
            if mdEdidAt 0 (block * 128 + i) <> 0xEE then u <- false
        u
    let advanceChunk () =
        curChunkIdx <- curChunkIdx + 1
        curChunkTry <- 0
    let defaultChunkReply t0 nTx t2 t3 =
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 then
            setChunkReply dpAuxCtlDone 17 dpAuxI2cReplyAck curChunkIdx
            advanceChunk ()
        else
            setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyAck

    // 2a. Parity between edpAuxXfer and mdAuxRaw using dpAuxDecodeCtlStatus.
    let statusCases =
        [| 0
           dpAuxCtlSendBusy ||| dpAuxCtlDone ||| (2 <<< 20)
           dpAuxCtlDone ||| (0 <<< 20)
           dpAuxCtlDone ||| (21 <<< 20)
           dpAuxCtlDone ||| dpAuxCtlTimeout ||| (2 <<< 20)
           dpAuxCtlDone ||| dpAuxCtlRxError ||| (2 <<< 20) |]
    let mutable rawParityOk = true
    for stBad in statusCases do
        resetEdid 0 1 (fun _ _ _ _ _ ->
            for i = 0 to 19 do pendingReply.[i] <- 0uy
            pendingReply.[0] <- byte 0x00
            pendingReply.[1] <- byte 0x5A
            auxCtlReg <- stBad)
        let struct (eOk, _, _, _, _) = edpAuxDpcdRead4 0 0x721 1 dRead dWrite dDelay
        let eAtt, e400, e500 = attempts, delay400, delay500
        resetEdid 0 1 (fun _ _ _ _ _ ->
            for i = 0 to 19 do pendingReply.[i] <- 0uy
            pendingReply.[0] <- byte 0x00
            pendingReply.[1] <- byte 0x5A
            auxCtlReg <- stBad)
        mdAuxHdr 9 0x721 1
        let mR = mdAuxXferMin 0 4 2
        let mOk = mR >= 2
        let expAtt = if (stBad &&& dpAuxCtlSendBusy) <> 0 then 1 else 5
        if eOk || mOk || eAtt <> attempts || e400 <> delay400 || e500 <> delay500 ||
           eAtt <> expAtt || e400 <> 5 || e500 <> 0 || mdAuxErrors <> 1 then
            rawParityOk <- false

    // 2b. Clean 8-chunk block 0 read.
    resetEdid 0 1 (fun t0 nTx t2 t3 _ -> defaultChunkReply t0 nTx t2 t3)
    let cleanOk =
        mdAuxEdidBlock 0 0 0 = 1 &&
        attempts = 12 && chunkAttempts = 8 && stopCount = 1 &&
        segSeen = -1 && offsetSeen = 0 &&
        delay400 = 0 && delay500 = 0 && mdAuxErrors = 0 &&
        mdEdidBlockOk 0 0 && blockMatches 0

    // 2c. Multi-chunk recovery: short-ACK, I2C DEFER (>5 tries), mixed native/I2C DEFER + short-ACK,
    //     and max-budget 4 short-ACKs recovering on try 5.
    resetEdid 0 2 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 then
            if curChunkIdx = 0 && curChunkTry = 1 then
                setChunkReply dpAuxCtlDone 9 dpAuxI2cReplyAck curChunkIdx
            elif curChunkIdx = 2 && curChunkTry <= 2 then
                setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyDefer
            elif curChunkIdx = 4 && curChunkTry <= 6 then
                setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyDefer
            elif curChunkIdx = 5 && curChunkTry = 1 then
                setChunkReply dpAuxCtlDone 16 dpAuxI2cReplyAck curChunkIdx
            elif curChunkIdx = 5 && curChunkTry = 2 then
                setStatusReply dpAuxCtlDone 1 dpAuxNativeReplyDefer
            elif curChunkIdx = 5 && curChunkTry = 3 then
                setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyDefer
            elif curChunkIdx = 5 && curChunkTry = 4 then
                setChunkReply dpAuxCtlDone 1 dpAuxI2cReplyAck curChunkIdx
            elif curChunkIdx = 7 && curChunkTry <= 4 then
                setChunkReply dpAuxCtlDone 5 dpAuxI2cReplyAck curChunkIdx
            else
                setChunkReply dpAuxCtlDone 17 dpAuxI2cReplyAck curChunkIdx
                advanceChunk ()
        else
            setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyAck)
    let multiRecOk =
        mdAuxEdidBlock 0 0 0 = 1 &&
        chunkAttempts = 25 && attempts = 29 && stopCount = 1 &&
        delay400 = 7 && delay500 = 10 && mdAuxErrors = 0 &&
        mdEdidBlockOk 0 0 && blockMatches 0

    // 2d. Persistent short-ACK exhaustion on chunk 3 (5 attempts, stops before chunk 4).
    resetEdid 0 3 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 && curChunkIdx = 3 then
            setChunkReply dpAuxCtlDone 16 dpAuxI2cReplyAck curChunkIdx
        else
            defaultChunkReply t0 nTx t2 t3)
    let shortExhaustOk =
        mdAuxEdidBlock 0 0 0 = 0 &&
        chunkAttempts = 8 && maxChunkSeen = 3 && stopCount = 1 &&
        delay400 = 5 && delay500 = 0 && mdAuxErrors = 1 &&
        rangeUntouched 0 48 &&
        mdEdidAt 0 0 = edidSrc.[0] && mdEdidAt 0 47 = edidSrc.[47]

    // 2e. Short-ACK on tries=4 after 4 I2C DEFERs fails immediately at attempt 5.
    resetEdid 0 4 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 && curChunkIdx = 2 then
            if curChunkTry <= 4 then setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyDefer
            else setChunkReply dpAuxCtlDone 12 dpAuxI2cReplyAck curChunkIdx
        else
            defaultChunkReply t0 nTx t2 t3)
    let deferThenShortFailOk =
        mdAuxEdidBlock 0 0 0 = 0 &&
        chunkAttempts = 7 && maxChunkSeen = 2 && stopCount = 1 &&
        delay500 = 4 && delay400 = 1 && mdAuxErrors = 1 &&
        rangeUntouched 0 32

    // 2f. Fail-fast on native NACK (0x10), I2C NACK (0x40), full-length I2C NACK,
    //     offset-write NACK, and oversized 18-byte ACK rejection.
    resetEdid 0 5 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 && curChunkIdx = 2 then
            setStatusReply dpAuxCtlDone 1 dpAuxNativeReplyNack
        else
            defaultChunkReply t0 nTx t2 t3)
    let natNackOk =
        mdAuxEdidBlock 0 0 0 = 0 &&
        chunkAttempts = 3 && maxChunkSeen = 2 && stopCount = 1 &&
        delay400 = 0 && delay500 = 0 && mdAuxErrors = 1 &&
        rangeUntouched 0 32

    resetEdid 0 6 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 && curChunkIdx = 4 then
            setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyNack
        else
            defaultChunkReply t0 nTx t2 t3)
    let i2cNackOk =
        mdAuxEdidBlock 0 0 0 = 0 &&
        chunkAttempts = 5 && maxChunkSeen = 4 && stopCount = 1 &&
        delay400 = 0 && delay500 = 0 && mdAuxErrors = 1 &&
        rangeUntouched 0 64

    resetEdid 0 7 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 && curChunkIdx = 1 then
            setChunkReply dpAuxCtlDone 17 dpAuxI2cReplyNack curChunkIdx
        else
            defaultChunkReply t0 nTx t2 t3)
    let i2cFullNackOk =
        mdAuxEdidBlock 0 0 0 = 0 &&
        chunkAttempts = 2 && maxChunkSeen = 1 && stopCount = 1 &&
        delay400 = 0 && delay500 = 0 && mdAuxErrors = 1 &&
        rangeUntouched 0 16

    resetEdid 0 8 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x40 && nTx = 5 && t2 = 0x50 then
            setStatusReply dpAuxCtlDone 1 dpAuxNativeReplyNack
        else
            defaultChunkReply t0 nTx t2 t3)
    let offsetNackOk =
        mdAuxEdidBlock 0 0 0 = 0 &&
        chunkAttempts = 0 && stopCount = 1 &&
        delay400 = 0 && delay500 = 0 && mdAuxErrors = 1 &&
        rangeUntouched 0 0

    resetEdid 0 9 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 && curChunkIdx = 0 then
            setChunkReply dpAuxCtlDone 18 dpAuxI2cReplyAck curChunkIdx
        else
            defaultChunkReply t0 nTx t2 t3)
    let oversizedAckOk =
        mdAuxEdidBlock 0 0 0 = 0 &&
        chunkAttempts = 1 && maxChunkSeen = 0 && stopCount = 1 &&
        delay400 = 0 && delay500 = 0 && mdAuxErrors = 0 &&
        rangeUntouched 0 0

    // 2g. Block 2 (seg = 1, offset = 0): segment write DEFER + chunk short-ACK & DEFER recovery.
    resetEdid 1 10 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x40 && nTx = 5 && t2 = 0x30 && segTry <= 2 then
            setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyDefer
        elif t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 then
            if curChunkIdx = 0 && curChunkTry = 1 then
                setChunkReply dpAuxCtlDone 9 dpAuxI2cReplyAck curChunkIdx
            elif curChunkIdx = 6 && curChunkTry <= 3 then
                setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyDefer
            else
                setChunkReply dpAuxCtlDone 17 dpAuxI2cReplyAck curChunkIdx
                advanceChunk ()
        else
            setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyAck)
    let segBlockOk =
        mdAuxEdidBlock 1 0 2 = 1 &&
        segSeen = 1 && offsetSeen = 0 && stopCount = 1 &&
        delay400 = 1 && delay500 = 5 && mdAuxErrors = 0 &&
        blockMatches 2 && rangeUntouched 0 0

    // 2h. Block 1 (seg = 0, offset = 128): transport-error recovery via dpAuxDecodeCtlStatus.
    resetEdid 0 11 (fun t0 nTx t2 t3 _ ->
        if t0 = 0x50 && nTx = 4 && t2 = 0x50 && t3 = 15 then
            if curChunkIdx = 0 && curChunkTry = 1 then
                setStatusReply (dpAuxCtlDone ||| dpAuxCtlTimeout) 17 dpAuxI2cReplyAck
            elif curChunkIdx = 5 && curChunkTry = 1 then
                setStatusReply (dpAuxCtlDone ||| dpAuxCtlRxError) 17 dpAuxI2cReplyAck
            else
                setChunkReply dpAuxCtlDone 17 dpAuxI2cReplyAck curChunkIdx
                advanceChunk ()
        else
            setStatusReply dpAuxCtlDone 1 dpAuxI2cReplyAck)
    let xportBlockOk =
        mdAuxEdidBlock 0 0 1 = 1 &&
        segSeen = -1 && offsetSeen = 128 && stopCount = 1 &&
        delay400 = 2 && delay500 = 0 && mdAuxErrors = 0 &&
        blockMatches 1 && rangeUntouched 0 0

    decodeOk && rawParityOk && cleanOk && multiRecOk && shortExhaustOk &&
    deferThenShortFailOk && natNackOk && i2cNackOk && i2cFullNackOk &&
    offsetNackOk && oversizedAckOk && segBlockOk && xportBlockOk

// Wave 25: fail-closed bounds guards for DP AUX / DPCD / I2C / EDID,
// oversized DPCD ACK clamping, GMBUS segment-write timeout/NAK & wait-phase
// fail-closed (s <> 1 aborts before mdGmbusRead128), and CTA-861 / DisplayID /
// mdParseEdid bounds guards on malformed extension blocks.
let checkGen9Wave25 () =
    let mdAuxIo = Array.zeroCreate<int> 9
    let mdTx = Array.zeroCreate<int> 20
    let mdRx = Array.zeroCreate<int> 20
    let mdEdidMax = 1024
    let mdEdid = Array.zeroCreate<int> (8 * mdEdidMax)
    let mdEdidLen = Array.zeroCreate<int> 8
    let mdModeCount = Array.zeroCreate<int> 8
    let mdSinkHdmi = Array.zeroCreate<int> 8
    let mdSinkMaxTmds = Array.zeroCreate<int> 8
    let mdSinkScdc = Array.zeroCreate<int> 8
    let mdSinkCta = Array.zeroCreate<int> 8
    let mdSinkYcc = Array.zeroCreate<int> 8
    let mdModes = Array.zeroCreate<int> (8 * 24 * 10)
    let mutable mdAuxErrors = 0
    let mutable mmioReads = 0
    let mutable mmioWrites = 0
    let mutable delays = 0

    // Mirror of drivers/graphics/intel/intel_dpaux.fs Wave 25 AUX/DPCD/I2C guards.
    let mutable auxReplyLen = 0
    let mutable auxReplyCode = 0
    let mdAuxRaw port n =
        if port < 0 || port >= mdAuxIo.Length || n < 1 || n > mdTx.Length then -1
        else
            mmioWrites <- mmioWrites + 1
            mmioReads <- mmioReads + 1
            mdRx.[0] <- auxReplyCode
            for i = 1 to auxReplyLen - 1 do
                mdRx.[i] <- 0x40 + i
            auxReplyLen
    let mdAuxHdr req addr len =
        mdTx.[0] <- (req <<< 4) ||| ((addr >>> 16) &&& 0xF)
        mdTx.[1] <- (addr >>> 8) &&& 0xFF
        mdTx.[2] <- addr &&& 0xFF
        mdTx.[3] <- len - 1
    let mdAuxXferMin port n minRx =
        if port < 0 || port >= mdAuxIo.Length || n < 1 || n > mdTx.Length || minRx < 1 || minRx > mdRx.Length then
            mdAuxErrors <- mdAuxErrors + 1
            -1
        else
            let len = mdAuxRaw port n
            if len < 0 then
                mdAuxErrors <- mdAuxErrors + 1
                -1
            else
                let cls = dpAuxClassifyReply mdRx.[0] len minRx
                if cls = dpAuxReplyAck then len
                else
                    mdAuxErrors <- mdAuxErrors + 1
                    -1
    let mdAuxXfer port n = mdAuxXferMin port n 1
    let mdDpcdRead port addr len =
        if port < 0 || port >= mdAuxIo.Length || addr < 0 || addr > 0xFFFFF || len < 1 || len > 16 then -1
        else
            mdAuxHdr 9 addr len
            let r = mdAuxXferMin port 4 (len + 1)
            if r < 0 then -1
            elif r - 1 < len then r - 1
            else len
    let mdDpcdWrite port addr len =
        if port < 0 || port >= mdAuxIo.Length || addr < 0 || addr > 0xFFFFF || len < 1 || len > 16 then -1
        else
            mdAuxHdr 8 addr len
            let r = mdAuxXfer port (4 + len)
            if r < 0 then -1 else len
    let mdI2cAddrOnly port req addr =
        if port < 0 || port >= mdAuxIo.Length || addr < 0 || addr > 0x7F then -1
        else
            mdTx.[0] <- (req &&& 0xF) <<< 4
            mdTx.[1] <- 0
            mdTx.[2] <- addr
            mdAuxXfer port 3
    let mdI2cWrite1 port addr v =
        if port < 0 || port >= mdAuxIo.Length || addr < 0 || addr > 0x7F then -1
        elif mdI2cAddrOnly port 4 addr < 0 then -1
        else
            mdAuxHdr 4 addr 1
            mdTx.[4] <- v
            mdAuxXfer port 5
    let mdAuxEdidBlock port slot block =
        if port < 0 || port >= mdAuxIo.Length || slot < 0 || slot >= mdEdidLen.Length || block < 0 || block >= 8 then 0
        else 1

    // 1. Fail-closed bounds guards: zero MMIO reads/writes, zero delays.
    let resetCounters () =
        mdAuxErrors <- 0
        mmioReads <- 0
        mmioWrites <- 0
        delays <- 0
    resetCounters ()
    let rawBoundsOk =
        mdAuxRaw -1 4 = -1 && mdAuxRaw 9 4 = -1 && mdAuxRaw 0 0 = -1 && mdAuxRaw 0 21 = -1 &&
        mmioReads = 0 && mmioWrites = 0 && delays = 0
    resetCounters ()
    let xferBoundsOk =
        mdAuxXferMin -1 4 1 = -1 && mdAuxXferMin 9 4 1 = -1 &&
        mdAuxXferMin 0 0 1 = -1 && mdAuxXferMin 0 21 1 = -1 &&
        mdAuxXferMin 0 4 0 = -1 && mdAuxXferMin 0 4 21 = -1 &&
        mdAuxErrors = 6 && mmioReads = 0 && mmioWrites = 0 && delays = 0
    resetCounters ()
    let dpcdBoundsOk =
        mdDpcdRead -1 0 1 = -1 && mdDpcdRead 9 0 1 = -1 &&
        mdDpcdRead 0 -1 1 = -1 && mdDpcdRead 0 0x100000 1 = -1 &&
        mdDpcdRead 0 0 0 = -1 && mdDpcdRead 0 0 17 = -1 &&
        mdDpcdWrite -1 0 1 = -1 && mdDpcdWrite 9 0 1 = -1 &&
        mdDpcdWrite 0 -1 1 = -1 && mdDpcdWrite 0 0x100000 1 = -1 &&
        mdDpcdWrite 0 0 0 = -1 && mdDpcdWrite 0 0 17 = -1 &&
        mmioReads = 0 && mmioWrites = 0 && mdAuxErrors = 0
    resetCounters ()
    let i2cBoundsOk =
        mdI2cAddrOnly -1 4 0x50 = -1 && mdI2cAddrOnly 9 4 0x50 = -1 &&
        mdI2cAddrOnly 0 4 -1 = -1 && mdI2cAddrOnly 0 4 0x80 = -1 &&
        mdI2cWrite1 -1 0x50 0 = -1 && mdI2cWrite1 9 0x50 0 = -1 &&
        mdI2cWrite1 0 -1 0 = -1 && mdI2cWrite1 0 0x80 0 = -1 &&
        mdAuxEdidBlock -1 0 0 = 0 && mdAuxEdidBlock 9 0 0 = 0 &&
        mdAuxEdidBlock 0 -1 0 = 0 && mdAuxEdidBlock 0 8 0 = 0 &&
        mdAuxEdidBlock 0 0 -1 = 0 && mdAuxEdidBlock 0 0 8 = 0 &&
        mmioReads = 0 && mmioWrites = 0 && mdAuxErrors = 0
    let reqMaskOk =
        auxReplyCode <- 0
        auxReplyLen <- 1
        mdI2cAddrOnly 0 0x14 0x50 = 1 && mdTx.[0] = 0x40
    // Oversized DPCD ACK returns requested len, never > len.
    auxReplyCode <- 0
    auxReplyLen <- 8
    let dpcdClampOk = mdDpcdRead 0 0x100 4 = 4 && mdDpcdRead 0 0x100 1 = 1

    // 2. GMBUS mock-MMIO: segment write timeout/NAK, wait-phase failure, clean read, bounds.
    let regGmbus0 = 0xC5100
    let regGmbus1 = 0xC5104
    let regGmbus2 = 0xC5108
    let regGmbus3 = 0xC510C
    let gmSwRdy = 1 <<< 30
    let gmCycleWait = 1 <<< 25
    let gmCycleIndex = 2 <<< 25
    let gmCycleStop = 4 <<< 25
    let gmHwWaitPhase = 1 <<< 14
    let gmHwRdy = 1 <<< 11
    let gmSatoer = 1 <<< 10
    let mutable gmScenario = 0
    let mutable gmStatus = 0
    let mutable gmStopCount = 0
    let mutable gmClearCount = 0
    let mutable gmReadCmdCount = 0
    let mutable gmSegCmdCount = 0
    let mutable gmReadWords = 0
    let mutable gmWrites = 0
    let gmRd r =
        if r = regGmbus2 then
            if gmScenario = 1 && gmSegCmdCount = 1 then 0 // seg write WaitRdy timeout
            elif gmScenario = 2 && gmSegCmdCount = 1 then gmSatoer // seg write NAK
            elif gmScenario = 3 && gmReadWords >= 32 then 0 // post-read wait-phase timeout
            elif gmScenario = 4 && gmReadWords >= 32 then gmSatoer // post-read wait-phase SATOER
            elif gmScenario = 5 && gmSegCmdCount = 1 then
                // seg write WaitRdy succeeds first, then WaitPhase sees SATOER
                let s = gmStatus
                gmStatus <- gmSatoer
                s
            else gmStatus
        elif r = regGmbus3 then
            let w = gmReadWords
            gmReadWords <- gmReadWords + 1
            if gmReadWords >= 32 then gmStatus <- gmHwWaitPhase
            else gmStatus <- gmHwRdy
            w ||| ((w + 1) <<< 8) ||| ((w + 2) <<< 16) ||| ((w + 3) <<< 24)
        else 0
    let gmWr r v =
        gmWrites <- gmWrites + 1
        if r = regGmbus1 then
            if v = (1 <<< 31) then
                gmClearCount <- gmClearCount + 1
                gmStatus <- 0
            elif (v &&& gmCycleStop) <> 0 then
                gmStopCount <- gmStopCount + 1
                gmStatus <- 0
            elif (v &&& gmSwRdy) <> 0 then
                let addr = (v >>> 1) &&& 0x7F
                if addr = 0x30 then
                    gmSegCmdCount <- gmSegCmdCount + 1
                    gmStatus <- gmHwRdy ||| gmHwWaitPhase
                elif addr = 0x50 && (v &&& gmCycleIndex) <> 0 then
                    gmReadCmdCount <- gmReadCmdCount + 1
                    gmReadWords <- 0
                    gmStatus <- gmHwRdy
    let gmWaitRdy () =
        let mutable n = 0
        while (gmRd regGmbus2) &&& (gmHwRdy ||| gmSatoer) = 0 && n < 20 do
            delays <- delays + 1
            n <- n + 1
        let st = gmRd regGmbus2
        if st &&& gmSatoer <> 0 then -1 elif st &&& gmHwRdy <> 0 then 1 else 0
    let gmWaitPhase () =
        let mutable n = 0
        while (gmRd regGmbus2) &&& (gmHwWaitPhase ||| gmSatoer) = 0 && n < 20 do
            delays <- delays + 1
            n <- n + 1
        let st = gmRd regGmbus2
        if st &&& gmSatoer <> 0 then -1 elif st &&& gmHwWaitPhase <> 0 then 1 else 0
    let gmStop () =
        gmWr regGmbus1 (gmSwRdy ||| gmCycleStop)
        gmWr regGmbus1 0
        gmWr regGmbus0 0
    let gmClear () =
        gmWr regGmbus1 (1 <<< 31)
        gmWr regGmbus1 0
        gmWr regGmbus0 0
    let gmWrite1 addr v =
        gmWr regGmbus3 v
        gmWr regGmbus1 (gmSwRdy ||| gmCycleWait ||| (1 <<< 16) ||| (addr <<< 1))
        let r = gmWaitRdy ()
        if r <> 1 then r else gmWaitPhase ()
    let gmRead128 slot dst index =
        if slot < 0 || slot >= mdEdidLen.Length || dst < 0 || dst + 128 > mdEdidMax then 0
        else
            gmWr regGmbus1 (gmSwRdy ||| gmCycleIndex ||| gmCycleWait ||| (128 <<< 16) ||| (index <<< 8) ||| (0x50 <<< 1) ||| 1)
            let mutable ok = 1
            let mutable i = 0
            while ok = 1 && i < 128 do
                let r = gmWaitRdy ()
                if r <> 1 then ok <- 0
                else
                    let v = gmRd regGmbus3
                    for b = 0 to 3 do
                        mdEdid.[slot * mdEdidMax + dst + i + b] <- (v >>> (8 * b)) &&& 0xFF
                i <- i + 4
            if ok = 1 && gmWaitPhase () <> 1 then ok <- 0
            ok
    let gmEdidBlock pin slot block =
        if slot < 0 || slot >= mdEdidLen.Length || block < 0 || block >= 8 then 0
        else
            gmWr regGmbus0 pin
            let seg = block / 2
            let s = if seg > 0 then gmWrite1 0x30 seg else 1
            let ok = if s <> 1 then 0 else gmRead128 slot (block * 128) ((block % 2) * 128)
            if ok = 1 then gmStop () else gmClear ()
            ok
    let gmReset sc =
        gmScenario <- sc
        gmStatus <- 0
        gmStopCount <- 0
        gmClearCount <- 0
        gmReadCmdCount <- 0
        gmSegCmdCount <- 0
        gmReadWords <- 0
        gmWrites <- 0
        delays <- 0
    gmReset 0
    let gmBoundsOk =
        gmEdidBlock 2 -1 0 = 0 && gmEdidBlock 2 8 0 = 0 &&
        gmEdidBlock 2 0 -1 = 0 && gmEdidBlock 2 0 8 = 0 &&
        gmRead128 0 (mdEdidMax - 64) 0 = 0 &&
        gmWrites = 0
    gmReset 1
    let gmSegTimeoutOk =
        gmEdidBlock 2 0 2 = 0 && gmSegCmdCount = 1 && gmReadCmdCount = 0 &&
        gmStopCount = 0 && gmClearCount = 1
    gmReset 2
    let gmSegNakOk =
        gmEdidBlock 2 0 2 = 0 && gmSegCmdCount = 1 && gmReadCmdCount = 0 &&
        gmStopCount = 0 && gmClearCount = 1 && delays = 0
    gmReset 3
    let gmPhaseTimeoutOk =
        gmEdidBlock 2 0 0 = 0 && gmReadCmdCount = 1 && gmStopCount = 0 && gmClearCount = 1
    gmReset 4
    let gmPhaseNakOk =
        gmEdidBlock 2 0 0 = 0 && gmReadCmdCount = 1 && gmStopCount = 0 && gmClearCount = 1
    gmReset 5
    let gmSegPhaseNakOk =
        gmEdidBlock 2 0 2 = 0 && gmSegCmdCount = 1 && gmReadCmdCount = 0 &&
        gmStopCount = 0 && gmClearCount = 1
    gmReset 0
    let gmClean0Ok =
        gmEdidBlock 2 0 0 = 1 && gmSegCmdCount = 0 && gmReadCmdCount = 1 &&
        gmStopCount = 1 && gmClearCount = 0 && mdEdid.[0] = 0 && mdEdid.[127] = 34
    gmReset 0
    let gmCleanSegOk =
        gmEdidBlock 2 0 2 = 1 && gmSegCmdCount = 1 && gmReadCmdCount = 1 &&
        gmStopCount = 1 && gmClearCount = 0 &&
        mdEdid.[256] = 0 && mdEdid.[383] = 34

    // 3. EDID / CTA-861 / DisplayID malformed block bounds checks (drivers/graphics/intel/intel_edid.fs mirror).
    let mdE slot i = mdEdid.[slot * mdEdidMax + i]
    let mdModeAdd slot clk ha va ht vt =
        let n = mdModeCount.[slot]
        if n < 24 && clk > 0 && ha > 0 && va > 0 && ht > ha && vt > va then
            let b = (slot * 24 + n) * 10
            mdModes.[b] <- clk
            mdModes.[b + 1] <- ha
            mdModes.[b + 5] <- va
            mdModeCount.[slot] <- n + 1
    let mdParseVsdb slot o len =
        if len >= 3 then
            let oui = (mdE slot (o + 1)) ||| ((mdE slot (o + 2)) <<< 8) ||| ((mdE slot (o + 3)) <<< 16)
            if oui = 0x000C03 then mdSinkHdmi.[slot] <- 1
            if oui = 0xC45DD8 && len >= 6 then
                mdSinkMaxTmds.[slot] <- (mdE slot (o + 5)) * 5000
                mdSinkScdc.[slot] <- ((mdE slot (o + 6)) >>> 7) &&& 1
    let mdParseCta slot b =
        mdSinkCta.[slot] <- 1
        let d = mdE slot (b + 2)
        if d >= 4 && d <= 127 then
            if (mdE slot (b + 3)) &&& 0x30 <> 0 then mdSinkYcc.[slot] <- 1
            let dataEnd = b + d
            let mutable o = b + 4
            while o < dataEnd do
                let hdr = mdE slot o
                let tag = hdr >>> 5
                let len = hdr &&& 0x1F
                if o + 1 + len > dataEnd then
                    o <- dataEnd
                else
                    if tag = 2 then
                        for k = 1 to len do
                            let svd = mdE slot (o + k)
                            let vic = if svd >= 129 && svd <= 192 then svd &&& 0x7F else svd
                            if vic = 16 then mdModeAdd slot 148500 1920 1080 2200 1125
                    if tag = 3 then mdParseVsdb slot o len
                    o <- o + 1 + len
    let mdParseDisplayId slot b =
        let s = b + 1
        let secLen = mdE slot (s + 1)
        let mutable o = s + 4
        let e =
            let cand = s + 4 + secLen
            if cand < b + 127 then cand else b + 127
        while o + 3 <= e do
            let tag = mdE slot o
            let len = mdE slot (o + 2)
            if o + 3 + len > e then
                o <- e
            else
                if tag = 0x03 || tag = 0x22 then
                    let mutable k = 0
                    while k + 20 <= len do
                        let baseO = o + 3 + k
                        let clk = ((mdE slot baseO) ||| ((mdE slot (baseO + 1)) <<< 8) ||| ((mdE slot (baseO + 2)) <<< 16)) + 1
                        let ha = (mdE slot (baseO + 4)) ||| ((mdE slot (baseO + 5)) <<< 8)
                        let hbl = (mdE slot (baseO + 6)) ||| ((mdE slot (baseO + 7)) <<< 8)
                        let va = (mdE slot (baseO + 12)) ||| ((mdE slot (baseO + 13)) <<< 8)
                        let vbl = (mdE slot (baseO + 14)) ||| ((mdE slot (baseO + 15)) <<< 8)
                        mdModeAdd slot (clk * (if tag = 0x03 then 10 else 1)) (ha + 1) (va + 1) (ha + hbl + 2) (va + vbl + 2)
                        k <- k + 20
                o <- o + 3 + len
    let mdParseEdid slot =
        if slot >= 0 && slot < mdEdidLen.Length then
            mdModeCount.[slot] <- 0
            mdSinkHdmi.[slot] <- 0
            mdSinkMaxTmds.[slot] <- 0
            mdSinkScdc.[slot] <- 0
            mdSinkCta.[slot] <- 0
            mdSinkYcc.[slot] <- 0
            let edidLen = if mdEdidLen.[slot] < mdEdidMax then mdEdidLen.[slot] else mdEdidMax
            if edidLen >= 128 then
                let mutable blk = 1
                while (blk + 1) * 128 <= edidLen do
                    let tag = mdE slot (blk * 128)
                    if tag = 0x02 then mdParseCta slot (blk * 128)
                    if tag = 0x70 then mdParseDisplayId slot (blk * 128)
                    blk <- blk + 1
    let clearSlot7 () =
        for i = 0 to mdEdidMax - 1 do
            mdEdid.[7 * mdEdidMax + i] <- 0
    // 3a. Valid CTA in block 7 with VIC 16 + HDMI 1.4 VSDB + HF-VSDB.
    clearSlot7 ()
    let b7 = 7 * mdEdidMax + 7 * 128
    mdEdid.[b7] <- 0x02
    mdEdid.[b7 + 2] <- 18
    mdEdid.[b7 + 3] <- 0x20
    mdEdid.[b7 + 4] <- (2 <<< 5) ||| 1
    mdEdid.[b7 + 5] <- 16
    mdEdid.[b7 + 6] <- (3 <<< 5) ||| 3
    mdEdid.[b7 + 7] <- 0x03
    mdEdid.[b7 + 8] <- 0x0C
    mdEdid.[b7 + 9] <- 0x00
    mdEdid.[b7 + 10] <- (3 <<< 5) ||| 6
    mdEdid.[b7 + 11] <- 0xD8
    mdEdid.[b7 + 12] <- 0x5D
    mdEdid.[b7 + 13] <- 0xC4
    mdEdid.[b7 + 15] <- 120 // 600 MHz
    mdEdid.[b7 + 16] <- 0x80 // SCDC present
    mdEdidLen.[7] <- 1024
    mdParseEdid 7
    let ctaValidOk =
        mdSinkCta.[7] = 1 && mdSinkYcc.[7] = 1 && mdSinkHdmi.[7] = 1 &&
        mdSinkMaxTmds.[7] = 600000 && mdSinkScdc.[7] = 1 && mdModeCount.[7] = 1
    // 3b. CTA with d = 200 (> 127) must be skipped safely without reading past block 7.
    clearSlot7 ()
    mdEdid.[b7] <- 0x02
    mdEdid.[b7 + 2] <- 200
    mdEdid.[b7 + 3] <- 0x20
    mdEdid.[b7 + 4] <- (2 <<< 5) ||| 1
    mdEdid.[b7 + 5] <- 16
    mdEdidLen.[7] <- 1024
    mdParseEdid 7
    let ctaBadDOk =
        mdSinkCta.[7] = 1 && mdSinkYcc.[7] = 0 && mdModeCount.[7] = 0 && mdSinkHdmi.[7] = 0
    // 3c. CTA with truncated HF-VSDB (len = 6 extending past dataEnd) must not parse VSDB.
    clearSlot7 ()
    mdEdid.[b7] <- 0x02
    mdEdid.[b7 + 2] <- 9
    mdEdid.[b7 + 4] <- (3 <<< 5) ||| 6
    mdEdid.[b7 + 5] <- 0xD8
    mdEdid.[b7 + 6] <- 0x5D
    mdEdid.[b7 + 7] <- 0xC4
    mdEdid.[b7 + 9] <- 120
    mdEdid.[b7 + 10] <- 0x80
    mdEdidLen.[7] <- 1024
    mdParseEdid 7
    let ctaTruncVsdbOk = mdSinkMaxTmds.[7] = 0 && mdSinkScdc.[7] = 0
    // 3d. DisplayID truncated timing block (len = 20 exceeding e) must not read past e.
    clearSlot7 ()
    mdEdid.[b7] <- 0x70
    mdEdid.[b7 + 2] <- 15 // e = b7 + 20
    mdEdid.[b7 + 5] <- 0x03
    mdEdid.[b7 + 7] <- 20 // needs 23 bytes, only 15 available
    mdEdid.[b7 + 8] <- 0xE7 // clk = 148500
    mdEdid.[b7 + 9] <- 0x39
    mdEdid.[b7 + 12] <- 0x7F
    mdEdid.[b7 + 13] <- 0x07
    mdEdid.[b7 + 14] <- 0x17
    mdEdid.[b7 + 15] <- 0x01
    mdEdid.[b7 + 20] <- 0x37
    mdEdid.[b7 + 21] <- 0x04
    mdEdid.[b7 + 22] <- 0x2C
    mdEdidLen.[7] <- 1024
    mdParseEdid 7
    let didTruncOk = mdModeCount.[7] = 0
    // 3e. Valid DisplayID type I block parses cleanly.
    mdEdid.[b7 + 2] <- 23 // e = b7 + 28 (exact fit for 3 + 20)
    mdParseEdid 7
    let didValidOk = mdModeCount.[7] = 1
    // 3f. Truncated mdEdidLen = 192 skips partial block 1; oversized mdEdidLen = 2048 caps safely.
    clearSlot7 ()
    let b1 = 7 * mdEdidMax + 128
    mdEdid.[b1] <- 0x02
    mdEdid.[b1 + 2] <- 4
    mdEdid.[b1 + 3] <- 0x20
    mdEdidLen.[7] <- 192
    mdParseEdid 7
    let edidTruncLenOk = mdSinkCta.[7] = 0
    mdEdidLen.[7] <- 2048
    mdParseEdid 7
    let edidCapLenOk = mdSinkCta.[7] = 1 && mdSinkYcc.[7] = 1

    rawBoundsOk && xferBoundsOk && dpcdBoundsOk && i2cBoundsOk && reqMaskOk && dpcdClampOk &&
    gmBoundsOk && gmSegTimeoutOk && gmSegNakOk && gmPhaseTimeoutOk && gmPhaseNakOk &&
    gmSegPhaseNakOk && gmClean0Ok && gmCleanSegOk &&
    ctaValidOk && ctaBadDOk && ctaTruncVsdbOk && didTruncOk && didValidOk &&
    edidTruncLenOk && edidCapLenOk

// Wave 26 regression checks: fail-closed DPCD/link-training guards, GMBUS/mdEdidAt
// bounds, HDMI SCDC write phase-failure fix, display-core CDCLK/PHY MMIO -1 guards,
// and EDID mode sync-order & bounds guards.
let checkGen9Wave26 () =
    // 1. drivers/graphics/intel/intel_dp.fs mirrors
    let moDpcdRev = Array.zeroCreate<int> 8
    let moMaxRate = Array.zeroCreate<int> 8
    let moMaxLanes = Array.zeroCreate<int> 8
    let moTps3 = Array.zeroCreate<int> 8
    let moTps4 = Array.zeroCreate<int> 8
    let moAuxRdInt = Array.zeroCreate<int> 8
    let moRateSel = Array.create 8 -1
    let moEdpRates = Array.zeroCreate<int> (8 * 8)
    let moKind = Array.zeroCreate<int> 8
    let moPipe = Array.create 8 -1
    let moRate = Array.zeroCreate<int> 8
    let moLanes = Array.zeroCreate<int> 8
    let tcLanes = Array.create 6 4
    let mdRx = Array.zeroCreate<int> 20
    let mdTx = Array.zeroCreate<int> 20
    let mdSt = Array.zeroCreate<int> 6
    let mutable auxOps = 0
    let mutable dpcdRet = 15
    let mutable isTcSlot = 0
    let mdRateOk r = if r = 162000 || r = 270000 || r = 540000 || r = 810000 then 1 else 0
    let mdDpcdWrite1 _ _ _ =
        auxOps <- auxOps + 1
        1
    let mdDpcdWrite _ _ len =
        auxOps <- auxOps + 1
        len
    let mdDpcdRead _ addr len =
        auxOps <- auxOps + 1
        if addr = 0x010 then 16 else dpcdRet
    let mdClearDpcd s =
        moDpcdRev.[s] <- 0
        moMaxRate.[s] <- 0
        moMaxLanes.[s] <- 0
        moTps3.[s] <- 0
        moTps4.[s] <- 0
        moAuxRdInt.[s] <- 0
        moRateSel.[s] <- -1
    let mdReadDpcd s =
        if s < 0 || s >= moRateSel.Length then 0
        else
            let _ = mdDpcdWrite1 s 0x600 1
            let n = mdDpcdRead s 0 15
            if n < 15 then
                mdClearDpcd s
                0
            else
                let maxLanes =
                    let l0 = max 1 (min 4 (mdRx.[3] &&& 0x1F))
                    if isTcSlot = 1 then min l0 tcLanes.[0] else l0
                if maxLanes < 1 then
                    mdClearDpcd s
                    0
                else
                    moDpcdRev.[s] <- mdRx.[1]
                    let bw = mdRx.[2]
                    moMaxLanes.[s] <- maxLanes
                    moTps3.[s] <- (mdRx.[3] >>> 6) &&& 1
                    moTps4.[s] <- (mdRx.[4] >>> 7) &&& 1
                    moMaxRate.[s] <- if bw >= 0x1E && moTps4.[s] = 1 then 810000 elif bw >= 0x14 then 540000 elif bw >= 0x0A then 270000 else 162000
                    moAuxRdInt.[s] <- mdRx.[15] &&& 0x7F
                    moRateSel.[s] <- -1
                    if s = 0 && moDpcdRev.[s] >= 0x13 then
                        let nr = mdDpcdRead s 0x010 16
                        if nr = 16 then
                            for i = 0 to 7 do
                                let v = mdRx.[1 + 2 * i] ||| (mdRx.[2 + 2 * i] <<< 8)
                                moEdpRates.[i] <- v * 20
                                if v <> 0 then moRateSel.[s] <- i
                    1
    let mdFits clk rate lanes =
        if clk > 0 && rate > 0 && lanes > 0 && int64 clk * 3L <= int64 rate * int64 lanes then 1 else 0
    let mdLaneStatus l = (mdSt.[l / 2] >>> (4 * (l % 2))) &&& 0xF
    let mdAllLanes s mask =
        if s < 0 || s >= moLanes.Length || moLanes.[s] < 1 || moLanes.[s] > 4 then 0
        else
            let mutable ok = 1
            for l = 0 to moLanes.[s] - 1 do
                if (mdLaneStatus l) &&& mask <> mask then ok <- 0
            ok
    let mdWritePattern s pat =
        if s < 0 || s >= moLanes.Length || moLanes.[s] < 1 || moLanes.[s] > 4 then -1
        else
            mdTx.[4] <- pat
            mdDpcdWrite s 0x102 (1 + moLanes.[s])
    let mdWriteLaneSet s =
        if s < 0 || s >= moLanes.Length || moLanes.[s] < 1 || moLanes.[s] > 4 then -1
        else mdDpcdWrite s 0x103 moLanes.[s]
    let mdLinkConfig s =
        if s < 0 || s >= moRateSel.Length || moRate.[s] <= 0 || moLanes.[s] < 1 || moLanes.[s] > 4 then 0
        else
            let mutable sel = -1
            if moRateSel.[s] >= 0 && moKind.[s] = 4 then
                for i = 0 to 7 do
                    if moEdpRates.[s * 8 + i] = moRate.[s] then sel <- i
            if sel < 0 && mdRateOk moRate.[s] = 0 then 0
            elif mdDpcdWrite s 0x107 2 <> 2 then 0
            elif sel >= 0 then
                if mdDpcdWrite1 s 0x101 (moLanes.[s] ||| 0x80) = 1 && mdDpcdWrite1 s 0x115 sel = 1 then 1 else 0
            else
                mdTx.[4] <- moRate.[s] / 27000
                mdTx.[5] <- moLanes.[s] ||| 0x80
                if mdDpcdWrite s 0x100 2 = 2 then 1 else 0
    let mdTrainGuard s =
        if s < 0 || s >= moLanes.Length || moPipe.[s] < 0 || moLanes.[s] < 1 || moLanes.[s] > 4 then 0
        else 1

    // 1a. mdReadDpcd bounds, stale reset, rev<0x13 rateSel clear, maxLanes clamp, tcLanes=0 fail-closed.
    auxOps <- 0
    let dpcdOobOk = mdReadDpcd -1 = 0 && mdReadDpcd 8 = 0 && auxOps = 0
    moDpcdRev.[0] <- 0x14; moMaxRate.[0] <- 540000; moMaxLanes.[0] <- 4
    moTps3.[0] <- 1; moTps4.[0] <- 1; moAuxRdInt.[0] <- 3; moRateSel.[0] <- 5
    dpcdRet <- 8
    let dpcdStaleFailOk =
        mdReadDpcd 0 = 0 && moDpcdRev.[0] = 0 && moMaxRate.[0] = 0 && moMaxLanes.[0] = 0 &&
        moTps3.[0] = 0 && moTps4.[0] = 0 && moAuxRdInt.[0] = 0 && moRateSel.[0] = -1
    dpcdRet <- 15
    moRateSel.[0] <- 3
    mdRx.[1] <- 0x12; mdRx.[2] <- 0x14; mdRx.[3] <- 0x1F; mdRx.[4] <- 0; mdRx.[15] <- 2
    let dpcdRevDropClampOk =
        mdReadDpcd 0 = 1 && moRateSel.[0] = -1 && moMaxLanes.[0] = 4 && moMaxRate.[0] = 540000
    isTcSlot <- 1; tcLanes.[0] <- 0; moRateSel.[0] <- 2
    let dpcdTcZeroOk =
        mdReadDpcd 0 = 0 && moMaxLanes.[0] = 0 && moMaxRate.[0] = 0 && moRateSel.[0] = -1
    isTcSlot <- 0; tcLanes.[0] <- 4

    // 1b. mdFits zero/negative & overflow safety.
    let fitsOk =
        mdFits 0 0 0 = 0 && mdFits 148500 0 4 = 0 && mdFits 148500 270000 0 = 0 &&
        mdFits -10 270000 4 = 0 && mdFits 1000000000 270000 4 = 0 &&
        mdFits 148500 270000 2 = 1 && mdFits 180000 270000 2 = 1 && mdFits 180001 270000 2 = 0

    // 1c. mdAllLanes, mdWritePattern, mdWriteLaneSet, mdLinkConfig, mdTrain* guards.
    mdSt.[0] <- 0x77; mdSt.[1] <- 0x77
    let allLanesOk =
        moLanes.[0] <- 0
        mdAllLanes 0 1 = 0 &&
        (moLanes.[0] <- 5; mdAllLanes 0 1 = 0) &&
        mdAllLanes -1 1 = 0 && mdAllLanes 8 1 = 0 &&
        (moLanes.[0] <- 2; mdAllLanes 0 1 = 1)
    auxOps <- 0
    moLanes.[0] <- 0
    let writeGuardOk =
        mdWritePattern 0 0x21 = -1 && mdWriteLaneSet 0 = -1 &&
        (moLanes.[0] <- 5; mdWritePattern 0 0x21 = -1 && mdWriteLaneSet 0 = -1) &&
        mdWritePattern -1 0x21 = -1 && mdWriteLaneSet 8 = -1 && auxOps = 0
    auxOps <- 0
    moKind.[0] <- 1; moRate.[0] <- 200000; moLanes.[0] <- 2; moRateSel.[0] <- -1
    let badRateZeroAuxOk = mdLinkConfig 0 = 0 && auxOps = 0
    moRate.[0] <- 0; moLanes.[0] <- 2
    let zeroRateOk = mdLinkConfig 0 = 0 && auxOps = 0
    moRate.[0] <- 270000; moLanes.[0] <- 0
    let zeroLaneCfgOk = mdLinkConfig 0 = 0 && auxOps = 0
    moKind.[0] <- 4; moRateSel.[0] <- 0; moEdpRates.[0] <- 324000; moRate.[0] <- 324000; moLanes.[0] <- 2
    let edpRateCfgOk = mdLinkConfig 0 = 1 && auxOps = 3
    auxOps <- 0
    moKind.[0] <- 1; moRateSel.[0] <- -1; moRate.[0] <- 270000; moLanes.[0] <- 2
    let stdRateCfgOk = mdLinkConfig 0 = 1 && mdTx.[4] = 10 && mdTx.[5] = 0x82 && auxOps = 2
    moPipe.[0] <- -1; moLanes.[0] <- 2
    let trainGuardOk =
        mdTrainGuard 0 = 0 &&
        (moPipe.[0] <- 0; moLanes.[0] <- 0; mdTrainGuard 0 = 0) &&
        (moLanes.[0] <- 5; mdTrainGuard 0 = 0) &&
        mdTrainGuard -1 = 0 && mdTrainGuard 8 = 0 &&
        (moLanes.[0] <- 2; mdTrainGuard 0 = 1)

    // 2. drivers/graphics/intel/intel_dpaux.fs mirrors: mdEdidAt, mdGmbusWrite1, mdGmbusRead128, mdGmbusEdidBlock.
    let mdEdidMax = 1024
    let mdEdid = Array.zeroCreate<int> (8 * mdEdidMax)
    mdEdid.[0] <- 0x42
    let mdEdidAt slot i =
        if slot < 0 || slot >= 8 || i < 0 || i >= mdEdidMax then 0
        else mdEdid.[slot * mdEdidMax + i]
    let edidAtOk =
        mdEdidAt -1 0 = 0 && mdEdidAt 8 0 = 0 && mdEdidAt 0 -1 = 0 && mdEdidAt 0 mdEdidMax = 0 && mdEdidAt 0 0 = 0x42

    // 3. GMBUS & drivers/graphics/intel/intel_modeset.fs mdScdcWrite mirrors.
    let gmHwWaitPhase = 1 <<< 14
    let gmHwRdy = 1 <<< 11
    let gmSatoer = 1 <<< 10
    let mutable gmWrites = 0
    let mutable gmStops = 0
    let mutable gmClears = 0
    let mutable gmPhaseWaits = 0
    let mutable gmWaitRdyRet = 1
    let mutable gmWaitPhaseRet = 1
    let gmWrite1 addr _ =
        if addr < 0 || addr > 0x7F then -1
        else gmWrites <- gmWrites + 1; 1
    let gmRead128 slot dst index =
        if slot < 0 || slot >= 8 || dst < 0 || dst + 128 > mdEdidMax || index < 0 || index > 128 then 0
        else gmWrites <- gmWrites + 1; 1
    let gmEdidBlock pin slot block =
        if pin <= 0 || slot < 0 || slot >= 8 || block < 0 || block >= 8 then 0
        else gmWrites <- gmWrites + 1; 1
    let mdScdcWrite pin off v =
        if pin <= 0 || off < 0 || off > 0xFF || v < 0 || v > 0xFF then -1
        else
            gmWrites <- gmWrites + 1
            let w = gmWaitRdyRet
            let r =
                if w <> 1 then w
                else
                    gmPhaseWaits <- gmPhaseWaits + 1
                    gmWaitPhaseRet
            if r = 1 then gmStops <- gmStops + 1 else gmClears <- gmClears + 1
            r
    let resetGm () =
        gmWrites <- 0; gmStops <- 0; gmClears <- 0; gmPhaseWaits <- 0
        gmWaitRdyRet <- 1; gmWaitPhaseRet <- 1
    resetGm ()
    let gmWave26BoundsOk =
        gmWrite1 -1 0 = -1 && gmWrite1 0x80 0 = -1 &&
        gmRead128 0 0 -1 = 0 && gmRead128 0 0 129 = 0 &&
        gmEdidBlock 0 0 0 = 0 && gmEdidBlock -1 0 0 = 0 &&
        gmWrites = 0 &&
        gmRead128 0 0 0 = 1 && gmRead128 0 0 128 = 1 && gmEdidBlock 1 0 0 = 1 && gmWrites = 3
    resetGm ()
    let scdcBoundsOk =
        mdScdcWrite 0 0x20 3 = -1 && mdScdcWrite -1 0x20 3 = -1 &&
        mdScdcWrite 2 -1 3 = -1 && mdScdcWrite 2 0x100 3 = -1 &&
        mdScdcWrite 2 0x20 -1 = -1 && mdScdcWrite 2 0x20 0x100 = -1 &&
        gmWrites = 0 && gmStops = 0 && gmClears = 0
    resetGm (); gmWaitRdyRet <- 0
    let scdcRdyTimeoutOk = mdScdcWrite 2 0x20 3 = 0 && gmPhaseWaits = 0 && gmStops = 0 && gmClears = 1
    resetGm (); gmWaitRdyRet <- -1
    let scdcRdyNakOk = mdScdcWrite 2 0x20 3 = -1 && gmPhaseWaits = 0 && gmStops = 0 && gmClears = 1
    resetGm (); gmWaitRdyRet <- 1; gmWaitPhaseRet <- 0
    let scdcPhaseTimeoutOk = mdScdcWrite 2 0x20 3 = 0 && gmPhaseWaits = 1 && gmStops = 0 && gmClears = 1
    resetGm (); gmWaitRdyRet <- 1; gmWaitPhaseRet <- -1
    let scdcPhaseNakOk = mdScdcWrite 2 0x20 3 = -1 && gmPhaseWaits = 1 && gmStops = 0 && gmClears = 1
    resetGm ()
    let scdcCleanOk =
        (gmHwWaitPhase ||| gmHwRdy ||| gmSatoer) <> 0 &&
        mdScdcWrite 2 0x20 3 = 1 && gmPhaseWaits = 1 && gmStops = 1 && gmClears = 0

    // 4. drivers/graphics/intel/intel_disp.fs mirrors: mdCd2x, mdSetCdclk, mdReadCdclk, mdPhyEnabled.
    let mdCd2x vco cdclk =
        if vco <= 0 || cdclk <= 0 then 0
        else
            let d = vco / cdclk
            if d >= 8 then 3 elif d >= 4 then 2 elif d >= 3 then 1 else 0
    let cd2xOk = mdCd2x 0 0 = 0 && mdCd2x 624000 0 = 0 && mdCd2x 624000 -1 = 0 && mdCd2x 624000 312000 = 0 && mdCd2x 1248000 312000 = 2
    let mutable curCdclk = 312000
    let mutable curVco = 624000
    let mutable dispWrites = 0
    let mdSetCdclk ratio cdclk =
        if cdclk <= 0 || ratio <= 0 then ()
        else
            dispWrites <- dispWrites + 1
            curCdclk <- cdclk
            curVco <- ratio * 24000
    mdSetCdclk 0 312000
    mdSetCdclk 26 0
    let setCdclkGuardOk = dispWrites = 0 && curCdclk = 312000 && curVco = 624000
    let mdReadCdclkNonSkl pll ctl =
        if pll <> -1 && (pll &&& (1 <<< 30)) <> 0 then
            if ctl <> -1 then
                curVco <- (pll &&& 0xFF) * 24000
                curCdclk <- (ctl &&& 0x7FF) * 500 + 1000
            else
                curVco <- 0; curCdclk <- 0
        else
            curVco <- 0; curCdclk <- 0
    let readCdclkOk =
        mdReadCdclkNonSkl -1 0x100; curVco = 0 && curCdclk = 0 &&
        (mdReadCdclkNonSkl ((1 <<< 30) ||| 26) -1; curVco = 0 && curCdclk = 0) &&
        (mdReadCdclkNonSkl ((1 <<< 30) ||| 26) 622; curVco = 624000 && curCdclk = 312000)
    let mdReadCdclkSkl lcpll ctrl1 ctl =
        if lcpll <> -1 && (lcpll &&& 1) <> 0 && ctrl1 <> -1 && ctl <> -1 then 1 else 0
    let readCdclkSklOk = mdReadCdclkSkl -1 0 0 = 0 && mdReadCdclkSkl 1 0 0 = 1
    let mdPhyEnabled hasMisc compRaw miscRaw =
        let comp = compRaw &&& (1 <<< 31)
        let misc = if hasMisc then miscRaw &&& (1 <<< 23) else 0
        if compRaw <> -1 && (not hasMisc || miscRaw <> -1) && comp <> 0 && misc = 0 then 1 else 0
    let phyEnabledOk =
        mdPhyEnabled false -1 0 = 0 && mdPhyEnabled true (1 <<< 31) -1 = 0 &&
        mdPhyEnabled false (1 <<< 31) 0 = 1 && mdPhyEnabled true (1 <<< 31) 0 = 1

    // 5. drivers/graphics/intel/intel_edid.fs mirrors: mdModeAdd sync-order & bounds, mdPreferred, mdRefreshMilliHz.
    let mdModesMax = 24
    let mfN = 10
    let mdModes = Array.zeroCreate<int> (8 * mdModesMax * mfN)
    let mdModeCount = Array.zeroCreate<int> 8
    let mdModeAt slot m f = mdModes.[(slot * mdModesMax + m) * mfN + f]
    let mdModeSet slot m f v = mdModes.[(slot * mdModesMax + m) * mfN + f] <- v
    let mdModeAdd slot clk ha hss hse ht va vss vse vt flags =
        if slot >= 0 && slot < mdModeCount.Length
           && clk > 0 && ha > 0 && va > 0 && ht > ha && vt > va
           && hss >= ha && hse > hss && hse <= ht && vss >= va && vse > vss && vse <= vt then
            let n = mdModeCount.[slot]
            let mutable dup = 0
            for i = 0 to n - 1 do
                if mdModeAt slot i 0 = clk && mdModeAt slot i 1 = ha && mdModeAt slot i 5 = va
                   && mdModeAt slot i 4 = ht && mdModeAt slot i 8 = vt then
                    dup <- 1
                    if flags &&& 4 <> 0 then mdModeSet slot i 9 ((mdModeAt slot i 9) ||| 4)
            if dup = 0 && n < mdModesMax then
                mdModeSet slot n 0 clk; mdModeSet slot n 1 ha; mdModeSet slot n 2 hss
                mdModeSet slot n 3 hse; mdModeSet slot n 4 ht; mdModeSet slot n 5 va
                mdModeSet slot n 6 vss; mdModeSet slot n 7 vse; mdModeSet slot n 8 vt
                mdModeSet slot n 9 flags
                mdModeCount.[slot] <- n + 1
    let mdPreferred slot =
        if slot < 0 || slot >= mdModeCount.Length then -1
        else
            let mutable best = -1
            for i = 0 to mdModeCount.[slot] - 1 do
                if best < 0 && (mdModeAt slot i 9) &&& 4 <> 0 then best <- i
            if best < 0 && mdModeCount.[slot] > 0 then best <- 0
            best
    let mdRefreshMilliHz slot m =
        if slot < 0 || slot >= mdModeCount.Length || m < 0 || m >= mdModeCount.[slot] then 0
        else
            let tot = int64 (mdModeAt slot m 4) * int64 (mdModeAt slot m 8)
            if tot = 0L then 0 else int (int64 (mdModeAt slot m 0) * 1000000L / tot)
    // Out-of-bounds slot and malformed sync descriptors rejected.
    mdModeAdd -1 148500 1920 2008 2052 2200 1080 1084 1089 1125 0
    mdModeAdd 8 148500 1920 2008 2052 2200 1080 1084 1089 1125 0
    mdModeAdd 0 148500 1920 1919 2052 2200 1080 1084 1089 1125 0 // hss < ha
    mdModeAdd 0 148500 1920 2008 2008 2200 1080 1084 1089 1125 0 // hse <= hss
    mdModeAdd 0 148500 1920 2008 2201 2200 1080 1084 1089 1125 0 // hse > ht
    mdModeAdd 0 148500 1920 2008 2052 2200 1080 1079 1089 1125 0 // vss < va
    mdModeAdd 0 148500 1920 2008 2052 2200 1080 1084 1084 1125 0 // vse <= vss
    mdModeAdd 0 148500 1920 2008 2052 2200 1080 1084 1126 1125 0 // vse > vt
    let edidRejectBadOk = mdModeCount.[0] = 0
    // Valid non-preferred mode added, malformed preferred duplicate must NOT set pref bit.
    mdModeAdd 0 148500 1920 2008 2052 2200 1080 1084 1089 1125 0
    mdModeAdd 0 148500 1920 2008 2008 2200 1080 1084 1089 1125 4
    let edidNoMutateDupOk = mdModeCount.[0] = 1 && mdModeAt 0 0 9 = 0
    // Zero-porch edge case (hss=ha, hse=ht, vss=va, vse=vt) accepted.
    mdModeAdd 0 74250 1280 1280 1650 1650 720 720 750 750 4
    let edidZeroPorchPrefOk =
        mdModeCount.[0] = 2 && mdPreferred 0 = 1 && mdPreferred -1 = -1 && mdPreferred 8 = -1
    let refreshBoundsOk =
        mdRefreshMilliHz -1 0 = 0 && mdRefreshMilliHz 8 0 = 0 &&
        mdRefreshMilliHz 0 -1 = 0 && mdRefreshMilliHz 0 2 = 0 &&
        mdRefreshMilliHz 0 0 = 60000

    dpcdOobOk && dpcdStaleFailOk && dpcdRevDropClampOk && dpcdTcZeroOk &&
    fitsOk && allLanesOk && writeGuardOk && badRateZeroAuxOk && zeroRateOk &&
    zeroLaneCfgOk && edpRateCfgOk && stdRateCfgOk && trainGuardOk &&
    edidAtOk && gmWave26BoundsOk && scdcBoundsOk && scdcRdyTimeoutOk &&
    scdcRdyNakOk && scdcPhaseTimeoutOk && scdcPhaseNakOk && scdcCleanOk &&
    cd2xOk && setCdclkGuardOk && readCdclkOk && readCdclkSklOk && phyEnabledOk &&
    edidRejectBadOk && edidNoMutateDupOk && edidZeroPorchPrefOk && refreshBoundsOk

// Wave 27 regression checks: PLL/WRPLL/clock-mux/combo-levels bounds & MMIO -1
// guards (drivers/graphics/intel/intel_pll.fs), Type-C/Dekel bounds & MMIO -1 & tcCalcPll overflow
// guards (drivers/graphics/intel/intel_tc.fs), SNPS/DG2 PHY bounds, MMIO -1 & 64-bit snpsPortClock
// overflow fix & SPI VBT guards (drivers/graphics/intel/intel_snps.fs), OpRegion/VBT parser bounds
// (drivers/graphics/intel/intel_vbt.fs), and HPD/hotplug/cold-start MMIO -1 guards (drivers/graphics/intel/intel_hpd.fs).
let checkGen9Wave27 () =
    // 1. drivers/graphics/intel/intel_pll.fs mirrors
    let mdPllUsers = Array.zeroCreate<int> 4
    let mdPllCfg0 = Array.zeroCreate<int> 4
    let mdPllCfg1 = Array.zeroCreate<int> 4
    let mdWrpllDividers =
        [| 2; 4; 6; 8; 10; 12; 14; 16; 18; 20; 24; 28; 30; 32; 36; 40
           42; 44; 48; 50; 52; 54; 56; 60; 64; 66; 68; 70; 72; 76; 78; 80
           84; 88; 90; 92; 96; 98; 100; 102; 3; 5; 7; 9; 15; 21 |]
    let mdCalcWrpll refKHz portClock =
        if portClock <= 0 || refKHz <= 0 then 0
        else
            let afe = int64 portClock * 5L
            let dcoMin = 7998000L
            let dcoMax = 10000000L
            let mid = (dcoMin + dcoMax) / 2L
            let mutable bestDiv = 0
            let mutable bestCent = dcoMax - dcoMin
            for dv in mdWrpllDividers do
                let dco = afe * int64 dv
                if dco <= dcoMax && dco >= dcoMin then
                    let c = if dco > mid then dco - mid else mid - dco
                    if c < bestCent then
                        bestCent <- c
                        bestDiv <- dv
            if bestDiv = 0 then 0 else bestDiv
    let mdPllAlloc pllCount slot cfg0 cfg1 =
        if slot < 0 || slot >= 31 then -1
        else
            let count = min mdPllUsers.Length pllCount
            let mutable pick = -1
            for i = 0 to count - 1 do
                if pick < 0 && mdPllUsers.[i] <> 0 && mdPllCfg0.[i] = cfg0 && mdPllCfg1.[i] = cfg1 then pick <- i
            for i = 0 to count - 1 do
                if pick < 0 && mdPllUsers.[i] = 0 then pick <- i
            if pick >= 0 then
                mdPllUsers.[pick] <- mdPllUsers.[pick] ||| (1 <<< slot)
                mdPllCfg0.[pick] <- cfg0
                mdPllCfg1.[pick] <- cfg1
            pick
    let mutable pllOffCalls = 0
    let mdPllRelease slot pll =
        if slot >= 0 && slot < 31 && pll >= 0 && pll < mdPllUsers.Length then
            mdPllUsers.[pll] <- mdPllUsers.[pll] &&& ~~~(1 <<< slot)
            if mdPllUsers.[pll] = 0 then pllOffCalls <- pllOffCalls + 1
    let mdPllOnGuard pll isSkl raw =
        if pll < 0 || pll >= 4 then 0
        elif raw = -1 then 0
        elif isSkl then (if (raw &&& (1 <<< (pll * 8))) <> 0 then 1 else 2)
        else (if (raw &&& (1 <<< 30)) <> 0 then 1 else 2)
    let mdDdiClockOnOk phy pll dpclkaMod =
        phy >= 0 && phy < 5 && pll >= 0 && pll <= 3 && dpclkaMod > 0
    let mdDpLevel vs pe =
        let v = max 0 (min 3 vs)
        let p = max 0 (min 3 pe)
        if v = 0 then p elif v = 1 then 4 + min p 2 elif v = 2 then 7 + min p 1 else 9
    let pllWrpllOk =
        mdCalcWrpll 24000 0 = 0 && mdCalcWrpll 24000 -148500 = 0 &&
        mdCalcWrpll 0 148500 = 0 && mdCalcWrpll 24000 1000000000 = 0 &&
        mdCalcWrpll 24000 148500 > 0
    let pllAllocRelOk =
        mdPllAlloc 4 -1 1 2 = -1 && mdPllAlloc 4 31 1 2 = -1 &&
        mdPllAlloc 8 0 0x11 0x22 = 0 && mdPllAlloc 8 1 0x11 0x22 = 0 &&
        mdPllAlloc 8 2 0x33 0x44 = 1 &&
        (mdPllRelease -1 0; mdPllRelease 31 0; mdPllRelease 0 -1; mdPllRelease 0 4;
         pllOffCalls = 0 && mdPllUsers.[0] = 3) &&
        (mdPllRelease 0 0; pllOffCalls = 0 && mdPllUsers.[0] = 2) &&
        (mdPllRelease 1 0; pllOffCalls = 1 && mdPllUsers.[0] = 0)
    let pllMmioOk =
        mdPllOnGuard -1 false (1 <<< 30) = 0 && mdPllOnGuard 4 false (1 <<< 30) = 0 &&
        mdPllOnGuard 1 false -1 = 0 && mdPllOnGuard 1 true -1 = 0 &&
        mdPllOnGuard 1 false (1 <<< 30) = 1 && mdPllOnGuard 1 true (1 <<< 8) = 1 &&
        not (mdDdiClockOnOk -1 0 3) && not (mdDdiClockOnOk 5 0 3) &&
        not (mdDdiClockOnOk 0 -1 3) && not (mdDdiClockOnOk 0 4 3) &&
        not (mdDdiClockOnOk 0 0 0) && mdDdiClockOnOk 4 3 3
    let dpLevelOk =
        mdDpLevel -1 -5 = 0 && mdDpLevel 0 3 = 3 && mdDpLevel 1 9 = 6 &&
        mdDpLevel 2 9 = 8 && mdDpLevel 9 9 = 9

    // 2. drivers/graphics/intel/intel_tc.fs mirrors
    let tcAllOnes v = if v = -1 then 1 else 0
    let tcPopcount v =
        let mutable n = 0
        for i = 0 to 3 do
            if (v >>> i) &&& 1 = 1 then n <- n + 1
        n
    let tcLiveAdlp tc de sde =
        if tc < 0 || tc >= 6 then 0
        elif de <> -1 && (de >>> (16 + tc)) &&& 1 = 1 then 1
        elif de <> -1 && (de >>> tc) &&& 1 = 1 then 2
        elif sde <> -1 && (sde >>> (24 + tc)) &&& 1 = 1 then 3
        else 0
    let tcLiveTgl tc sp sde =
        if tc < 0 || tc >= 6 then 0
        else
            let idx = tc % 2
            if tcAllOnes sp = 0 && (sp >>> (8 * idx + 5)) &&& 1 = 1 then 1
            elif tcAllOnes sp = 0 && (sp >>> (8 * idx + 6)) &&& 1 = 1 then 2
            elif tcAllOnes sde = 0 && (sde >>> (24 + tc)) &&& 1 = 1 then 3
            else 0
    let tcConnectAdlp tc mode healthRaw readyRaw sp pmsRaw =
        if tc < 0 || tc >= 6 then 0
        else
            let health = if tcAllOnes healthRaw = 1 then 0 else (healthRaw >>> 15) &&& 1
            let ready = if tcAllOnes readyRaw = 1 then 0 else (readyRaw >>> 2) &&& 1
            let idx = tc % 2
            let asg = if tcAllOnes sp = 1 then 0 else (sp >>> (8 * idx)) &&& 0xF
            let pms = if tcAllOnes pmsRaw = 1 then 0 else (pmsRaw >>> idx) &&& 1
            let lanes = if mode = 3 then 4 else tcPopcount asg
            if health = 1 && ready = 1 && (mode = 3 || (pms = 1 && lanes > 0)) then 1 else 0
    let tcCalcPllOk refKHz clock isDp =
        if clock <= 0 || refKHz <= 0 then 0
        else
            let dmin = if isDp = 1 then 8100000L else 7992000L
            let dmax = if isDp = 1 then 8100000L else 10000000L
            let mutable dco = 0
            for div1 in [7; 5; 3; 2] do
                for div2 = 10 downto 1 do
                    if dco = 0 then
                        let d = int64 div1 * int64 div2 * int64 clock * 5L
                        if d >= dmin && d <= dmax then dco <- int d
            if dco = 0 then 0 elif dco / (refKHz * 2) > 255 then 0 else 1
    let tcLevelVal (t: int[]) level =
        if t.Length < 3 then 0
        else
            let lv = max 0 (min (t.Length / 3 - 1) level)
            let e = lv * 3
            (t.[e + 1] <<< 13) ||| (t.[e + 2] <<< 8) ||| t.[e]
    let tcLiveOk =
        tcLiveAdlp -1 (1 <<< 16) 0 = 0 && tcLiveAdlp 6 (1 <<< 16) 0 = 0 &&
        tcLiveAdlp 0 -1 -1 = 0 && tcLiveAdlp 0 -1 (1 <<< 24) = 3 &&
        tcLiveAdlp 0 (1 <<< 16) 0 = 1 && tcLiveAdlp 0 1 0 = 2 &&
        tcLiveTgl -1 0x20 0 = 0 && tcLiveTgl 6 0x20 0 = 0 &&
        tcLiveTgl 0 -1 -1 = 0 && tcLiveTgl 0 0x20 0 = 1 && tcLiveTgl 0 0 (1 <<< 24) = 3
    let tcConnectOk =
        tcConnectAdlp -1 1 (1 <<< 15) (1 <<< 2) 0xF 1 = 0 &&
        tcConnectAdlp 0 1 -1 (1 <<< 2) 0xF 1 = 0 &&
        tcConnectAdlp 0 1 (1 <<< 15) -1 0xF 1 = 0 &&
        tcConnectAdlp 0 1 (1 <<< 15) (1 <<< 2) -1 1 = 0 &&
        tcConnectAdlp 0 1 (1 <<< 15) (1 <<< 2) 0xF -1 = 0 &&
        tcConnectAdlp 0 3 -1 (1 <<< 2) 0 0 = 0 &&
        tcConnectAdlp 0 1 (1 <<< 15) (1 <<< 2) 0xF 1 = 1
    let tcPllLvlOk =
        tcCalcPllOk 0 270000 1 = 0 && tcCalcPllOk 24000 0 1 = 0 &&
        tcCalcPllOk 24000 -270000 1 = 0 && tcCalcPllOk 24000 1000000000 1 = 0 &&
        tcCalcPllOk 24000 270000 1 = 1 && tcCalcPllOk 38400 540000 1 = 1 &&
        tcLevelVal [||] 0 = 0 &&
        tcLevelVal [| 7; 0; 1; 2; 0; 8 |] -3 = (1 <<< 8 ||| 7) &&
        tcLevelVal [| 7; 0; 1; 2; 0; 8 |] 99 = (8 <<< 8 ||| 2)

    // 3. drivers/graphics/intel/intel_snps.fs mirrors: snpsPortClock 64-bit math on real DG2 MPLLB entries + guards.
    let snpsPortClock phy divRaw div2 f1 f2 =
        if phy < 0 || phy > 5 then 0
        else
            let refShift = ((div2 >>> 12) &&& 7) - 1
            if divRaw = -1 || div2 = -1 || f1 = -1 || f2 = -1 || refShift < 0 || refShift > 6 then 0
            else
                let div = divRaw &&& ~~~(1 <<< 31)
                let refclk = int64 (100000 >>> refShift)
                let fracEn = (f1 >>> 31) &&& 1
                let quot = if fracEn = 1 then int64 (f2 &&& 0xFFFF) else 0L
                let rem = if fracEn = 1 then int64 ((f2 >>> 16) &&& 0xFFFF) else 0L
                let den = if fracEn = 1 then int64 (max 1 (f1 &&& 0xFFFF)) else 1L
                let mult = int64 ((div2 &&& 0xFFF) / 2 + 16)
                let tx = (div >>> 5) &&& 7
                let d = 10L <<< (tx + 16)
                let num = refclk * ((mult <<< 16) + quot) + (refclk * rem + den / 2L) / den
                int ((num + d / 2L) / d)
    let snpsPllLocked phy v =
        if phy < 0 || phy > 5 || v = -1 then 0 else (v >>> 30) &&& 1
    let snpsLevelClamp hdmi level = if hdmi = 1 then 9 else max 0 (min level 9)
    let snpsRows =
        [| 162000, 0x2A000440, 0x20E2, ((1 <<< 31) ||| 0x40000005), 0x39999
           270000, 0x2B000020, 0x20B8, 0x40000001, 0x0
           540000, 0x2B000000, 0x20B8, 0x40000001, 0x0
           810000, 0x28000000, 0x2124, 0x40000001, 0x0
           148500, 0x2B000440, 0x9056, ((1 <<< 31) ||| 0x40000005), 0x26666
           297000, 0x2B000420, 0x9056, ((1 <<< 31) ||| 0x4000FFFF), 0x66666666
           594000, 0x2B000400, 0x9056, ((1 <<< 31) ||| 0x40000005), 0x26666 |]
    let snpsClockOk =
        snpsPortClock -1 0x2A000440 0x20E2 ((1 <<< 31) ||| 0x40000005) 0x39999 = 0 &&
        snpsPortClock 6 0x2A000440 0x20E2 ((1 <<< 31) ||| 0x40000005) 0x39999 = 0 &&
        snpsPortClock 5 -1 0x20E2 0x40000001 0 = 0 &&
        snpsPortClock 0 0x2A000440 -1 0x40000001 0 = 0 &&
        snpsPortClock 0 0x2A000440 0x00E2 0x40000001 0 = 0 && // refShift = -1
        (snpsRows |> Array.forall (fun (exp, div, div2, f1, f2) ->
            let got = snpsPortClock 5 (div ||| (1 <<< 31)) div2 f1 f2
            abs (got - exp) <= 1)) &&
        snpsPllLocked -1 (1 <<< 30) = 0 && snpsPllLocked 6 (1 <<< 30) = 0 &&
        snpsPllLocked 5 -1 = 0 && snpsPllLocked 5 (1 <<< 30) = 1 &&
        snpsLevelClamp 0 -5 = 0 && snpsLevelClamp 0 42 = 9 && snpsLevelClamp 1 0 = 9

    // 4. drivers/graphics/intel/intel_vbt.fs mirrors: vbtCheck bounds, vbtFindBlock header bounds & reset, child size guard.
    let vbtCheck sigV vbtSize bdbOff bdbSig =
        if sigV <> 0x54425624 then 0
        elif vbtSize < 0x30 || bdbOff < 0x30 || bdbOff + 0x16 > vbtSize then 0
        elif bdbSig <> 0x534f4942 then 0
        else 1
    let mutable vbtBlockSize = 99
    let vbtFindBlockOk hdr e =
        vbtBlockSize <- 0
        if hdr < 0x16 || e < hdr then 0 else 1
    let vbtChildSafe csize = (csize >= 4, csize >= 26)
    let vbtOk =
        vbtCheck 0x54425624 0x20 0x30 0x534f4942 = 0 &&
        vbtCheck 0x54425624 0x100 0x20 0x534f4942 = 0 &&
        vbtCheck 0x54425624 0x40 0x30 0x534f4942 = 0 && // 0x30 + 0x16 > 0x40
        vbtCheck 0x54425624 0x46 0x30 0x534f4942 = 1 &&
        vbtFindBlockOk 0x10 0x40 = 0 && vbtBlockSize = 0 &&
        vbtFindBlockOk 0x16 0x10 = 0 && vbtBlockSize = 0 &&
        vbtFindBlockOk 0x16 0x40 = 1 &&
        vbtChildSafe 3 = (false, false) &&
        vbtChildSafe 16 = (true, false) &&
        vbtChildSafe 26 = (true, true)

    // 5. drivers/graphics/intel/intel_hpd.fs mirrors: MMIO -1 fail-closed guards for live/powered/lit/poll/slot/adopt.
    let mdLive slots s bit sde =
        if s < 0 || s >= slots || sde = -1 then 0 else (sde >>> bit) &&& 1
    let mdPipePowered ctl =
        if ctl = -1 || (ctl &&& 1) = 0 then 0 else 1
    let mdFirmwareLit tcRaw pcRaw =
        if tcRaw = -1 || pcRaw = -1 then 0
        elif ((tcRaw >>> 31) &&& 1) = 1 && ((pcRaw >>> 31) &&& 1) = 1 then 1
        else 0
    let mutable hpdW1c = 0
    let mutable hpdEvents = 0
    let mdHpdPoll raw mask =
        if raw <> -1 then
            let iir = raw &&& mask
            if iir <> 0 then
                hpdW1c <- hpdW1c + 1
                hpdEvents <- hpdEvents + 1
    let mdHpdSlotAt v sh =
        if v <> -1 then
            let st = (v >>> sh) &&& 3
            if st <> 0 then hpdW1c <- hpdW1c + 1
    let hpdOk =
        mdLive 4 -1 16 (1 <<< 16) = 0 && mdLive 4 4 16 (1 <<< 16) = 0 &&
        mdLive 4 0 16 -1 = 0 && mdLive 4 0 16 (1 <<< 16) = 1 &&
        mdPipePowered -1 = 0 && mdPipePowered 0 = 0 && mdPipePowered 1 = 1 &&
        mdFirmwareLit -1 (1 <<< 31) = 0 && mdFirmwareLit (1 <<< 31) -1 = 0 &&
        mdFirmwareLit (1 <<< 31) (1 <<< 31) = 1 &&
        (mdHpdPoll -1 0x0F0000; mdHpdSlotAt -1 4; hpdW1c = 0 && hpdEvents = 0) &&
        (mdHpdPoll 0x010000 0x0F0000; mdHpdSlotAt 0x20 4; hpdW1c = 2 && hpdEvents = 1)

    pllWrpllOk && pllAllocRelOk && pllMmioOk && dpLevelOk &&
    tcLiveOk && tcConnectOk && tcPllLvlOk &&
    snpsClockOk && vbtOk && hpdOk

// Wave 28: intel_disp, intel_audio, and intel_modeset MMIO -1, bounds, shift, div-by-zero, and CTA/ELD guards.
let checkGen9Wave28 () =
    // 1. mdWait fails closed on MMIO -1 (even when (-1 &&& mask) = want), succeeds on real match, times out on mismatch.
    let mdWaitSim (samples: int[]) (mask: int) (want: int) =
        let mutable i = 0
        let mutable value = samples.[0]
        while (value = -1 || (value &&& mask) <> want) && i + 1 < samples.Length do
            i <- i + 1
            value <- samples.[i]
        if value <> -1 && (value &&& mask) = want then 1 else 0
    let waitOk =
        mdWaitSim [| -1; -1; -1 |] (1 <<< 30) (1 <<< 30) = 0 &&
        mdWaitSim [| -1; 0; (1 <<< 30) |] (1 <<< 30) (1 <<< 30) = 1 &&
        mdWaitSim [| -1; -1 |] (-1) (-1) = 0 &&
        mdWaitSim [| 0; 0 |] (1 <<< 30) (1 <<< 30) = 0 &&
        mdWaitSim [| 0; 0x05 |] 0x05 0x05 = 1

    // 2. mdRmw skips write when MMIO read returns -1; normal read-modify-write otherwise.
    let mutable rmwWrites = 0
    let mutable rmwLast = 0
    let mdRmwSim cur clear set =
        if cur <> -1 then
            rmwWrites <- rmwWrites + 1
            rmwLast <- (cur &&& ~~~clear) ||| set
    let rmwOk =
        (mdRmwSim -1 (1 <<< 23) (1 <<< 4); rmwWrites = 0) &&
        (mdRmwSim 0x00800001 (1 <<< 23) (1 <<< 4); rmwWrites = 1 && rmwLast = 0x00000011)

    // 3. mdPcode aborts before touching data/mbox registers if initial busy wait fails.
    let mutable pcodeWrites = 0
    let mdPcodeSim ok0 ok1 data0 =
        if ok0 = 0 then -1
        else
            pcodeWrites <- pcodeWrites + 3
            if ok1 = 1 then data0 else -1
    let pcodeOk =
        (mdPcodeSim 0 1 0x42 = -1 && pcodeWrites = 0) &&
        (mdPcodeSim 1 0 0x42 = -1 && pcodeWrites = 3) &&
        (mdPcodeSim 1 1 0x42 = 0x42 && pcodeWrites = 6)

    // 4. Power-well / fuse PG / pipe bounds guards.
    let mdWellIdxOk idx = idx >= 0 && idx <= 15
    let mdFusePgOk pg = pg >= 0 && pg <= 27
    let mdPipeOk pipes pipe = pipe >= 0 && pipe < pipes
    let wellBoundsOk =
        not (mdWellIdxOk -1) && mdWellIdxOk 0 && mdWellIdxOk 15 && not (mdWellIdxOk 16) &&
        not (mdFusePgOk -1) && mdFusePgOk 0 && mdFusePgOk 27 && not (mdFusePgOk 28) &&
        not (mdPipeOk 3 -1) && mdPipeOk 3 0 && mdPipeOk 3 2 && not (mdPipeOk 3 3)

    // 5. Combo PHY bounds, hasMisc/master shift bounds, procmon & phyInit MMIO -1 skip-write.
    let phyCount = 5
    let mdPhyHasMiscSim mask phy = if phy < 0 || phy > 31 then 0 else (mask >>> phy) &&& 1
    let mutable phyWrites = 0
    let mdProcmonSim phy infoRaw =
        if phy >= 0 && phy < phyCount && infoRaw <> -1 then
            phyWrites <- phyWrites + 3
    let mdPhyInitSim phy dw8Raw dccRaw =
        if phy >= 0 && phy < phyCount then
            if dw8Raw <> -1 then phyWrites <- phyWrites + 1
            if dccRaw <> -1 then phyWrites <- phyWrites + 1
    let phyOk =
        mdPhyHasMiscSim 0x3 -1 = 0 && mdPhyHasMiscSim 0x3 32 = 0 && mdPhyHasMiscSim 0x3 1 = 1 &&
        (mdProcmonSim -1 0; mdProcmonSim 5 0; mdProcmonSim 0 -1; phyWrites = 0) &&
        (mdPhyInitSim 0 -1 -1; phyWrites = 0) &&
        (mdPhyInitSim 0 0 -1; mdProcmonSim 0 0x01000000; phyWrites = 4) &&
        (mdPhyInitSim 0 0 0; phyWrites = 6)

    // 6. CDCLK odd/short-table bounds, squash table mismatch bounds, DBUF MMIO -1 skip-write.
    let mdCalcCdclkSim (t: int[]) minKHz =
        if t.Length < 2 then 0
        else
            let mutable best = 0
            let mutable i = 0
            while i + 1 < t.Length do
                if best = 0 && t.[i] >= minKHz then best <- t.[i]
                i <- i + 2
            if best = 0 then t.[(t.Length / 2) * 2 - 2] else best
    let mdSquashSim (cdclk38: int[]) (squash: int[]) cdclk =
        let mutable w = 0
        let mutable k = 0
        while k < squash.Length && 2 * k < cdclk38.Length do
            if cdclk38.[2 * k] = cdclk then w <- squash.[k]
            k <- k + 1
        w
    let mutable dbufWrites = 0
    let mdDbufWrSim curRaw = if curRaw <> -1 then dbufWrites <- dbufWrites + 1
    let cdclkDbufOk =
        mdCalcCdclkSim [||] 100000 = 0 &&
        mdCalcCdclkSim [| 172800 |] 100000 = 0 &&
        mdCalcCdclkSim [| 172800; 18; 307200; 32; 999999 |] 200000 = 307200 &&
        mdCalcCdclkSim [| 172800; 18; 307200; 32; 999999 |] 500000 = 307200 &&
        mdSquashSim [| 163200; 34 |] [| 0x8888; 0x9248; 0xA4A4 |] 163200 = 0x8888 &&
        mdSquashSim [| 163200; 34 |] [| 0x8888; 0x9248; 0xA4A4 |] 244800 = 0 &&
        (mdDbufWrSim -1; dbufWrites = 0) &&
        (mdDbufWrSim 0x40000000; dbufWrites = 1)

    // 7. Audio CTA bounds, corrupt d > 127, and truncated data-block guard.
    let edidSim = Array.zeroCreate<int> 256
    edidSim.[128] <- 0x02 // CTA tag
    edidSim.[129] <- 0x03 // rev 3
    let parseCtaHasAudio (d: int) (blocks: int[]) =
        edidSim.[130] <- d
        for k = 0 to blocks.Length - 1 do edidSim.[132 + k] <- blocks.[k]
        let b = 128
        let dLim = if edidSim.[b + 2] >= 4 && edidSim.[b + 2] <= 127 then b + edidSim.[b + 2] else b
        let mutable has = 0
        let mutable o = b + 4
        let mutable stop = 0
        while o < dLim && stop = 0 do
            let hdr = edidSim.[o]
            let nextO = o + 1 + (hdr &&& 0x1F)
            if nextO > dLim then stop <- 1
            else
                if hdr >>> 5 = 1 then has <- 1
                o <- nextO
        has
    let audioCtaOk =
        // Corrupt d=200 (>127) must stop without reading audio block at offset 4.
        parseCtaHasAudio 200 [| (1 <<< 5) ||| 3; 0x09; 0x07; 0x07 |] = 0 &&
        // Truncated audio block (len=6 > remaining 4 bytes) must fail closed.
        parseCtaHasAudio 8 [| (1 <<< 5) ||| 6; 0x09; 0x07; 0x07 |] = 0 &&
        // Valid 3-byte SAD block (hdr=0x23) within d=8 must be detected.
        parseCtaHasAudio 8 [| (1 <<< 5) ||| 3; 0x09; 0x07; 0x07 |] = 1 &&
        // Valid block after a 2-byte vendor/color block (d=11).
        parseCtaHasAudio 11 [| (2 <<< 5) ||| 2; 1; 2; (1 <<< 5) ||| 3; 0x09; 0x07; 0x07 |] = 1

    // 8. Audio mdAudioOff negative slot guard, adAcquireWell idx bounds, adReply ELD len clamp, and waitVblank -1 skip.
    let slots = [| -1; 0; -1; -1 |]
    let mutable offHits = 0
    let mdAudioOffSim maxSlots s =
        if s >= 0 && s < maxSlots then
            for t = 0 to 3 do
                if slots.[t] = s then
                    offHits <- offHits + 1
                    slots.[t] <- -1
    let clampEldLen t rawLen = if t >= 0 && t < 4 then max 0 (min 128 rawLen) else 0
    let mutable vblankWaits = 0
    let waitVblankSim p f0 =
        if p >= 0 && p < 4 && f0 <> -1 then vblankWaits <- vblankWaits + 1
    let audioGuardsOk =
        (mdAudioOffSim 4 -1; mdAudioOffSim 4 4; offHits = 0 && slots.[1] = 0) &&
        (mdAudioOffSim 4 0; offHits = 1 && slots.[1] = -1) &&
        clampEldLen -1 20 = 0 && clampEldLen 4 20 = 0 &&
        clampEldLen 0 -5 = 0 && clampEldLen 0 200 = 128 && clampEldLen 1 28 = 28 &&
        (waitVblankSim -1 10; waitVblankSim 4 10; waitVblankSim 0 -1; vblankWaits = 0) &&
        (waitVblankSim 0 10; vblankWaits = 1)

    // 9. Modeset guards: mdModeFits positive dims/clock, mdFindVic stride-11 bounds, mdPipeSlices shift bounds,
    //    mdDdbUpdate PLANE_SURF -1 skip, mdPlaneOn zero-dim guard, mdFuncCtl lane-shift clamp, mdVddOn -1 guards.
    let mdModeFitsSim clk hact vact =
        if clk <= 0 || clk > 594000 || hact <= 0 || hact > 5120 || vact <= 0 || vact > 4096 then 0 else 1
    let mdFindVicSim (vicTbl: int[]) clk =
        if clk <= 0 then 0
        else
            let mutable i = 0
            let mutable found = 0
            while i + 10 < vicTbl.Length do
                if vicTbl.[i + 1] = clk then found <- vicTbl.[i]
                i <- i + 11
            found
    let mdPipeSlicesSim (tbl: int[]) p mask =
        if p < 0 || p > 3 then 0 else (tbl.[mask &&& 0xF] >>> (4 * p)) &&& 0xF
    let mutable surfWrites = 0
    let mdReArmSim surf = if surf <> -1 then surfWrites <- surfWrites + 1
    let mdPlaneOnDimOk p w h = p >= 0 && p < 4 && w > 0 && h > 0
    let mdFuncCtlDpLanes lanes = ((max 1 lanes) - 1) <<< 1
    let mutable vddRmw = 0
    let mutable vddDelayed = 0
    let mdVddOnSim ppCtl ppStat =
        if ppCtl <> -1 && (ppCtl &&& 8) = 0 then
            vddRmw <- vddRmw + 1
            if ppStat <> -1 && (ppStat &&& (1 <<< 31)) = 0 then
                vddDelayed <- vddDelayed + 1
    let tglTbl = [| 0; 0x3; 0x30; 0x12; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0 |]
    let modesetOk =
        mdModeFitsSim 0 1920 1080 = 0 && mdModeFitsSim -1 1920 1080 = 0 &&
        mdModeFitsSim 148500 0 1080 = 0 && mdModeFitsSim 148500 1920 0 = 0 &&
        mdModeFitsSim 148500 1920 1080 = 1 &&
        mdFindVicSim (Array.create 15 0) 0 = 0 &&
        mdFindVicSim [| 16; 148500; 0; 0; 0; 0; 0; 0; 0; 0; 0; 99; 297000 |] 297000 = 0 &&
        mdFindVicSim [| 16; 148500; 0; 0; 0; 0; 0; 0; 0; 0; 0 |] 148500 = 16 &&
        mdPipeSlicesSim tglTbl -1 3 = 0 && mdPipeSlicesSim tglTbl 4 3 = 0 &&
        mdPipeSlicesSim tglTbl 0 3 = 2 && mdPipeSlicesSim tglTbl 1 3 = 1 &&
        (mdReArmSim -1; surfWrites = 0) && (mdReArmSim 0x1000000; surfWrites = 1) &&
        not (mdPlaneOnDimOk -1 1920 1080) && not (mdPlaneOnDimOk 4 1920 1080) &&
        not (mdPlaneOnDimOk 0 0 1080) && not (mdPlaneOnDimOk 0 1920 0) &&
        mdPlaneOnDimOk 0 1920 1080 &&
        mdFuncCtlDpLanes 0 = 0 && mdFuncCtlDpLanes -3 = 0 && mdFuncCtlDpLanes 1 = 0 && mdFuncCtlDpLanes 4 = 6 &&
        (mdVddOnSim -1 0; vddRmw = 0 && vddDelayed = 0) &&
        (mdVddOnSim 0 -1; vddRmw = 1 && vddDelayed = 0) &&
        (mdVddOnSim 0 0; vddRmw = 2 && vddDelayed = 1)

    waitOk && rmwOk && pcodeOk && wellBoundsOk && phyOk &&
    cdclkDbufOk && audioCtaOk && audioGuardsOk && modesetOk

// Wave 29: intel_scanout and intel_platforms bounds, div-by-zero, overflow, and MMIO -1 guards.
let checkGen9Wave29 () =
    // 1. readPlane rejects out-of-range pipe/gen/aperture without touching MMIO, and rejects size/stride = -1.
    let mutable rpReads = 0
    let rpReadCounting r = rpReads <- rpReads + 1; r
    let rpBoundsOk =
        readPlane 0x5916 9 -1 0x10000000L rpReadCounting = None &&
        readPlane 0x5916 9 4 0x10000000L rpReadCounting = None &&
        readPlane 0x5916 0 0 0x10000000L rpReadCounting = None &&
        readPlane 0x5916 9 0 0L rpReadCounting = None &&
        rpReads = 0
    let rpBase = function
        | 0x70180 -> 0x84000000
        | 0x70190 -> (1079 <<< 16) ||| 1919
        | 0x70188 -> 120
        | 0x7019C | 0x701AC -> 0x01000000
        | 0x701A4 -> 0
        | _ -> 0
    let rpMmioOk =
        readPlane 0x5916 9 0 0x10000000L rpBase = Some (struct (0x01000000, 1920, 1080, 7680)) &&
        readPlane 0x5916 9 0 0x10000000L (fun r -> if r = 0x70190 then -1 else rpBase r) = None &&
        readPlane 0x5916 9 0 0x10000000L (fun r -> if r = 0x70188 then -1 else rpBase r) = None

    // 2. externalRoute rejects pipe < 0 or pipe > 2 with zero MMIO reads.
    let mutable erReads = 0
    let erRead r = erReads <- erReads + 1; r
    let erOk =
        externalRoute -1 erRead = None &&
        externalRoute 3 erRead = None &&
        erReads = 0

    // 3. dpMnBpc fails closed on non-positive clock/rate/lanes/bpc (no div-by-zero) and avoids 32-bit denom overflow.
    let mnOk =
        dpMnBpc 0 270000 2 8 = struct (0, 0, 0, 0) &&
        dpMnBpc 148500 0 2 8 = struct (0, 0, 0, 0) &&
        dpMnBpc 148500 270000 0 8 = struct (0, 0, 0, 0) &&
        dpMnBpc 148500 270000 2 0 = struct (0, 0, 0, 0) &&
        dpMnBpc -148500 270000 2 8 = struct (0, 0, 0, 0) &&
        dpMnBpc 148500 270000 2 -6 = struct (0, 0, 0, 0) &&
        (let struct (dm, dn, lm, ln) = dpMnBpc 148500 0x10000000 4 8
         dn = 0x800000 && ln = 0x80000 && dm = ((63 <<< 25) ||| 3480) && lm = 290)

    // 4. sklDdbAlloc avoids 32-bit overflow when summing large widths.
    let ddbAllocOk =
        let struct (s0, e0) = sklDdbAlloc 0 3 0x40000000 0x40000000 0
        let struct (s1, e1) = sklDdbAlloc 1 3 0x40000000 0x40000000 0
        s0 = 0 && e0 = 446 && s1 = 446 && e1 = 892

    // 5. vbtBlcEntryOffset / vbtBlcControlOffset reject negative blockSize and huge overflowing entrySize.
    let vbtOffOk =
        vbtBlcEntryOffset -1 3 0 = -1 &&
        vbtBlcEntryOffset 100 0x10000000 0 = -1 &&
        vbtBlcEntryOffset 100 3 0 = 1 &&
        vbtBlcControlOffset 200 -1 3 0 = -1 &&
        vbtBlcControlOffset 200 100 0x10000000 0 = -1 &&
        vbtBlcControlOffset 200 100 3 0 = 65

    // 6. audioPowerRefNext clamps corrupt negative refcount on increment.
    let refOk =
        audioPowerRefNext -3 1 = 1 &&
        audioPowerRefNext 0 1 = 1 &&
        audioPowerRefNext 2 1 = 3 &&
        audioPowerRefNext 0 -1 = 0 &&
        audioPowerRefNext 5 0 = 0

    // 7. sklWmBlocks avoids 32-bit overflow for huge widths (stays positive).
    let wmOverflowOk =
        sklWmBlocks 1920 148500 0 = 16 &&
        sklWmBlocks 0x20000000 148500 0 = 4194305

    // 8. sklDpClock rejects out-of-range ports and MMIO -1 without spurious reads.
    let mutable dcReads = 0
    let dcRead r = dcReads <- dcReads + 1; r
    let dcOk =
        sklDpClock -1 dcRead = 0 &&
        sklDpClock 5 dcRead = 0 &&
        dcReads = 0 &&
        sklDpClock 0 (fun r -> dcReads <- dcReads + 1; if r = 0x6C05C then -1 else 1) = 0 &&
        dcReads = 1 &&
        sklDpClock 0 (function 0x6C05C -> 1 | 0x6C060 -> 1 | 0x6C058 -> -1 | _ -> 0) = 0 &&
        sklDpClock 0 (function 0x6C05C -> 1 | 0x6C060 -> 1 | 0x6C058 -> 3 | _ -> 0) = 270000

    // 9. sklIdleLink returns None if the trailing DP_TP_CTL read returns -1 (instead of reporting Enhanced = true).
    let mutable tpCtlReads = 0
    let idleRead (failLastTpCtl: bool) r =
        match r with
        | 0x45404 -> 0x50000001 ||| 4
        | 0x45008 | 0x46010 -> 0xC0000000
        | 0x6C058 -> 3 // DPLL0 270 MHz, no SSC
        | 0x6C05C -> 1
        | 0x6C060 -> 1
        | 0x6F800 | 0x6F900 | 0x7F008 | 0x6F400 | 0x64400 -> 0
        | 0x70008 | 0x60400 | 0x70080 | 0x71008 | 0x61400 | 0x71080 | 0x72008 | 0x62400 | 0x72080 -> 0
        | 0x64000 -> 0x80000002 // port A, 2 lanes
        | 0x64040 ->
            tpCtlReads <- tpCtlReads + 1
            if failLastTpCtl && tpCtlReads = 2 then -1 else 0x80000300 ||| (1 <<< 18)
        | 0xC7204 -> 5
        | 0xC7200 -> 0x80000008
        | _ -> 0
    let idleOk =
        (tpCtlReads <- 0; sklIdleLink (idleRead true) = None) &&
        (tpCtlReads <- 0;
         match sklIdleLink (idleRead false) with
         | Some l -> l.Port = 0 && l.Rate = 270000 && l.Lanes = 2 && l.Enhanced
         | None -> false)

    // 10. startSklPipeBpc rejects ddb = -1, wm = -1, and high-bit-set ddb (0x80000000) cleanly.
    let linkA = { Port = 0; Rate = 270000; Lanes = 2; Enhanced = true }
    let timing =
        { Clock = 148500; Width = 1920; HStart = 2008; HEnd = 2052; HTotal = 2200
          Height = 1080; VStart = 1084; VEnd = 1089; VTotal = 1125; Flags = 0 }
    let spBase ddb wm r =
        match r with
        | 0x45404 -> 0x50000001 ||| 4
        | 0x45008 | 0x46010 -> 0xC0000000
        | 0x6C058 -> 3
        | 0x6C05C -> 1
        | 0x6C060 -> 1
        | 0x64000 -> 0x80000002
        | 0x64040 -> 0x80000300 ||| (1 <<< 18)
        | 0xC7204 -> 5
        | 0xC7200 -> 0x80000008
        | 0x7027C -> ddb
        | 0x70240 -> wm
        | _ -> 0
    let mutable spWrites = 0
    let spWrite _ _ = spWrites <- spWrites + 1
    let spOk =
        not (startSklPipeBpc linkA timing 8 false 0x100000 7680 0x10000000L (spBase -1 0x80000020) spWrite (fun _ -> ())) &&
        not (startSklPipeBpc linkA timing 8 false 0x100000 7680 0x10000000L (spBase (891 <<< 16) -1) spWrite (fun _ -> ())) &&
        not (startSklPipeBpc linkA timing 8 false 0x100000 7680 0x10000000L (spBase 0x80000000 0x80000020) spWrite (fun _ -> ())) &&
        spWrites = 0

    // 11. intel_platforms mdI / mdPhyType bounds mirrors.
    let mdISim count idx = if idx >= 0 && idx < count then idx else 0
    let mdPhyTypeSim (types: int[]) s = if s >= 0 && s < types.Length then types.[s] else 0
    let platOk =
        mdISim 6 -1 = 0 && mdISim 6 6 = 0 && mdISim 6 5 = 5 &&
        mdPhyTypeSim [| 1; 2 |] -1 = 0 && mdPhyTypeSim [| 1; 2 |] 2 = 0 && mdPhyTypeSim [| 1; 2 |] 1 = 2

    rpBoundsOk && rpMmioOk && erOk && mnOk && ddbAllocOk && vbtOffOk &&
    refOk && wmOverflowOk && dcOk && idleOk && spOk && platOk

// Wave 30: dpMnBpc/dpAudioMaud/sklWmBlocks overflow & oversubscription guards, sklTrans*/sklBalanceLegShift/ddiBufCtrlVal
// bounds, sklIdleLink MMIO -1 guard, intel_disp CDCLK/DBUF/PHY/refclk guards, intel_modeset DDB/WM/linetime div-zero
// & pipe/transcoder bounds, and intel_platforms mdPt bounds.
let checkGen9Wave30 () =
    // 1. dpMnBpc rejects bpc > 16, lanes > 4, and oversubscribed 24-bit M values that would corrupt TU bits [30:25].
    let mnOk =
        dpMnBpc 148500 270000 2 17 = struct (0, 0, 0, 0) &&
        dpMnBpc 148500 270000 2 0x40000000 = struct (0, 0, 0, 0) &&
        dpMnBpc 148500 270000 5 8 = struct (0, 0, 0, 0) &&
        dpMnBpc 148500 0x7FFFFFFF 0x7FFFFFFF 8 = struct (0, 0, 0, 0) &&
        dpMnBpc 594000 162000 1 8 = struct (0, 0, 0, 0) &&
        (let struct (dm, dn, lm, ln) = dpMnBpc 148500 270000 2 8
         dn = 0x800000 && ln = 0x80000 && (dm >>> 25) = 63 && lm > 0 && lm < 0x80000)

    // 2. dpAudioMaud rejects naud > 0xFFFFF and overflowing rate * naud products (no int64 wrap).
    let maudOk =
        dpAudioMaud 48000 270000 0x100000 = 0 &&
        dpAudioMaud 0x40000000 270000 0xFFFFF = 0 &&
        dpAudioMaud 0x7FFFFFFF 810000 0x7FFFFFFF = 0 &&
        dpAudioMaud 48000 270000 dpAudioNaudDefault = 2983

    // 3. sklWmBlocks saturates instead of wrapping negative on huge pixelClkKHz * latencyUs.
    let wmOk =
        sklWmBlocks 1920 148500 0 = 16 &&
        sklWmBlocks 1920 0x7FFFFFFF 0x7FFFFFFF = 0x7FFFFFFF &&
        sklWmEncode true 1 (sklWmBlocks 1920 0x7FFFFFFF 0x7FFFFFFF) 500 = 0 &&
        sklWmBlocks 1920 148500 20 >= 16

    // 4. sklTransBase / sklTransReg / sklTransConfReg reject out-of-range non-eDP pipes (0..3 valid).
    let transOk =
        sklTransBase true -1 = 0x6F000 &&
        sklTransBase false -1 = -1 &&
        sklTransBase false 4 = -1 &&
        sklTransBase false 3 = 0x63000 &&
        sklTransReg false -1 0x60400 = -1 &&
        sklTransReg false 4 0x60400 = -1 &&
        sklTransReg false 2 0x60400 = 0x62400 &&
        sklTransConfReg false -1 = -1 &&
        sklTransConfReg false 4 = -1 &&
        sklTransConfReg false 3 = 0x73008

    // 5. ddiBufCtrlVal clamps DP lanes to [1..4] so lanes <= 0 cannot corrupt register bits.
    let ddiBufOk =
        ddiBufCtrlVal 12 1 true 0 0 0 0 = 0x80000000 &&
        ddiBufCtrlVal 12 1 true -4 0 0 0 = 0x80000000 &&
        ddiBufCtrlVal 12 1 true 8 0 0 0 = 0x80000006 &&
        ddiBufCtrlVal 9 0 true 2 0x10 0 0 = 0x80000012

    // 6. sklBalanceLegShift guards port outside 0..4 (consistent with mask/disable helpers).
    let balOk =
        sklBalanceLegShift -1 = 0 &&
        sklBalanceLegShift 5 = 0 &&
        sklBalanceLegShift 0 = 8 &&
        sklBalanceLegShift 4 = 20

    // 7. sklIdleLink fails closed when DDI_BUF_CTL read returns -1 (not treated as an enabled port).
    let idleRead (failBufCtl: bool) r =
        match r with
        | 0x45404 -> 0x50000001 ||| 4
        | 0x45008 | 0x46010 -> 0xC0000000
        | 0x6C058 -> 3
        | 0x6C05C -> 1
        | 0x6C060 -> 1
        | 0x64000 -> if failBufCtl then -1 else 0x80000002
        | 0x64040 -> 0x80000300 ||| (1 <<< 18)
        | 0xC7204 -> 5
        | 0xC7200 -> 0x80000008
        | _ -> 0
    let idleOk =
        sklIdleLink (idleRead true) = None &&
        (match sklIdleLink (idleRead false) with
         | Some l -> l.Port = 0 && l.Rate = 270000 && l.Lanes = 2 && l.Enhanced
         | None -> false)

    // 8. intel_disp mirrors: mdPhyBase, mdCdclkRatio, mdCdclkCtl decimal clamp, PLL fail-closed, mdReadRefclk -1, regDbufCtl.
    let mdPhyBaseSim (bases: int[]) phy = if phy >= 0 && phy < bases.Length then bases.[phy] else 0
    let mdCdclkRatioSim cdclk = if cdclk <= 0 then 0 else 16
    let mdCdclkCtlSim cd2x cdclk =
        let dec = if cdclk < 1000 then 0 else min 0x7FF ((cdclk - 1000) / 500)
        (7 <<< 19) ||| (cd2x <<< 22) ||| dec
    let mdSetCdclkCommitSim pllOk curCdclk targetCdclk =
        if pllOk = 1 then targetCdclk else curCdclk
    let mdReadRefclkSim dssm =
        let r = if dssm = -1 then 0 else (dssm >>> 29) &&& 7
        if r = 1 then 19200 elif r = 2 then 38400 else 24000
    let regDbufCtlSim s =
        if s = 0 then 0x45008
        elif s = 1 then 0x44FE8
        elif s = 2 then 0x44300
        elif s = 3 then 0x44304
        else -1
    let phyBases = [| 0x162000; 0x6C000; 0x160000; 0x161000; 0x16B000 |]
    let dispOk =
        mdPhyBaseSim phyBases -1 = 0 && mdPhyBaseSim phyBases 5 = 0 && mdPhyBaseSim phyBases 1 = 0x6C000 &&
        mdCdclkRatioSim 0 = 0 && mdCdclkRatioSim -1 = 0 && mdCdclkRatioSim 192000 = 16 &&
        mdCdclkCtlSim 2 0 = ((7 <<< 19) ||| (2 <<< 22)) &&
        mdCdclkCtlSim 2 500 = ((7 <<< 19) ||| (2 <<< 22)) &&
        mdCdclkCtlSim 2 2000000 = ((7 <<< 19) ||| (2 <<< 22) ||| 0x7FF) &&
        mdCdclkCtlSim 0 192000 = ((7 <<< 19) ||| 382) &&
        mdSetCdclkCommitSim 0 192000 552000 = 192000 &&
        mdSetCdclkCommitSim 1 192000 552000 = 552000 &&
        mdReadRefclkSim -1 = 24000 &&
        mdReadRefclkSim (1 <<< 29) = 19200 &&
        mdReadRefclkSim (2 <<< 29) = 38400 &&
        regDbufCtlSim -1 = -1 && regDbufCtlSim 4 = -1 && regDbufCtlSim 3 = 0x44304

    // 9. intel_modeset & intel_platforms mirrors: mdDdbCalc sl=0/int64, mdWmBlocks, mdBufCfg, WM_LINETIME div-zero, mdPt bounds.
    let mdDdbCalcSim sl w =
        if sl = 0 || w <= 0 then struct (0, 0)
        else
            let rs = 0L
            let re = 2048L
            struct (int rs, int re)
    let mdWmBlocksSim w = if w <= 0 then 0 else int ((int64 w * 4L + 511L) / 512L) + 1
    let mdBufCfgSim s e = if s < 0 || e <= s then 0 else s ||| ((e - 1) <<< 16)
    let mdLinetimeSim htot clk =
        if clk > 0 && htot > 0 then
            let v = (int64 htot * 8000L + int64 clk - 1L) / int64 clk
            if v > 0x1FFL then 0x1FF elif v < 0L then 0 else int v
        else 0
    let mdPtSim (ports: int[]) s = if s >= 0 && s < ports.Length then ports.[s] else ports.[0]
    let modesetOk =
        mdDdbCalcSim 0 1920 = struct (0, 0) &&
        mdDdbCalcSim 3 0 = struct (0, 0) &&
        mdDdbCalcSim 3 1920 = struct (0, 2048) &&
        mdWmBlocksSim 0 = 0 && mdWmBlocksSim -100 = 0 && mdWmBlocksSim 1920 = 16 &&
        mdBufCfgSim -1 100 = 0 && mdBufCfgSim 10 10 = 0 && mdBufCfgSim 10 20 = (10 ||| (19 <<< 16)) &&
        mdLinetimeSim 2200 0 = 0 && mdLinetimeSim 2200 -100 = 0 && mdLinetimeSim 0 148500 = 0 &&
        mdLinetimeSim 2200 148500 = 119 && mdLinetimeSim 10000 1000 = 0x1FF &&
        mdPtSim [| 10; 20; 30 |] -1 = 10 && mdPtSim [| 10; 20; 30 |] 3 = 10 && mdPtSim [| 10; 20; 30 |] 2 = 30

    mnOk && maudOk && wmOk && transOk && ddiBufOk && balOk && idleOk && dispOk && modesetOk

// Wave 31: sklWrpllGetFreq -1 guard; TC/Dekel bounds, tcRmw/tcDpMode -1,
// tcCalcPll int64 overflow/m2int, tcClocksOn lock gating; PLL mdDpclkaShift
// div-zero & mdSetLevelsCombo -1; HPD mdAdoptPipe/mdAdoptFirmware -1, int64
// DP M/N & masked ln div-zero, mdHpdPollDe tc=-1; DP mdPickSstLinkAfter
// lanes=0 non-loop & mdAdjust clamp; GMBUS mdGmbusRead128 overflow; VBT
// vbtCheck overflow & vbtLocate signed RVDA/RVDS; CDCLK PLL invalid ratio;
// modeset mdDpAudioLinkCheck slot bounds & adCtaBlock clamp.
let checkGen9Wave31 () =
    // 1. Direct sklWrpllGetFreq MMIO -1 fail-closed check (bit 31 is set in -1).
    let wrpllOk =
        sklWrpllGetFreq -1 0 = 0 &&
        sklWrpllGetFreq 0x80000100 -1 = 0 &&
        sklWrpllGetFreq -1 -1 = 0 &&
        (let struct (ok, c1, c2) = sklCalcWrpll 148500
         ok && abs (sklWrpllGetFreq c1 c2 - 148500) < 1000)

    // 2. intel_tc mirrors: bounds, tcRmw/tcDpMode -1, tcCalcPll int64/m2int, tcClocksOn lock gate.
    let tcRmwSim readVal clr set =
        if readVal = -1 then None else Some ((readVal &&& ~~~clr) ||| set)
    let tcDpModeSim r0 r1 =
        r0 <> -1 && r1 <> -1
    let tcCalcPllTdcSim (rf: int) (dco: int) =
        if rf <= 0 || dco <= 0 then struct (0, 0)
        else
            let rf64 = int64 rf
            let m1 = 2L
            let m2int64 = int64 dco / (rf64 * m1)
            if m2int64 <= 0L || m2int64 > 255L then struct (0, 0)
            else struct (int m2int64, int ((2000000000L / (132L * rf64) + 5L) / 10L))
    let tcClocksOnGateSim pllLocked =
        if pllLocked = 1 then 1 else 0
    let tcOk =
        tcRmwSim -1 0xF 0x5 = None &&
        tcRmwSim 0x12 0xF 0x5 = Some 0x15 &&
        not (tcDpModeSim -1 0) && not (tcDpModeSim 0 -1) && tcDpModeSim 0 0 &&
        tcCalcPllTdcSim 24000 8100000 = struct (168, 63) &&
        tcCalcPllTdcSim 38400 8100000 = struct (105, 39) &&
        tcCalcPllTdcSim 20000000 8100000 = struct (0, 0) &&
        tcCalcPllTdcSim 10000 8100000 = struct (0, 0) &&
        tcClocksOnGateSim 0 = 0 && tcClocksOnGateSim 1 = 1

    // 3. intel_pll mirrors: mdDpclkaShift div-zero guard & mdSetLevelsCombo -1 RMW skip.
    let mdDpclkaShiftSim dpclkaMod phy =
        if dpclkaMod > 0 then (phy % dpclkaMod) * 2 else 0
    let mdSetLevelsRmwSim cur mask set =
        if cur = -1 then None else Some ((cur &&& ~~~mask) ||| set)
    let pllOk =
        mdDpclkaShiftSim 0 2 = 0 && mdDpclkaShiftSim -1 2 = 0 && mdDpclkaShiftSim 3 4 = 2 &&
        mdSetLevelsRmwSim -1 (1 <<< 31) 0 = None &&
        mdSetLevelsRmwSim 0x80000005 (1 <<< 31) 0 = Some 5

    // 4. intel_hpd mirrors: mdAdoptPipe -1/src/int64 M/N/masked ln=0, mdAdoptFirmware -1, mdHpdPollDe tc=-1.
    let mdAdoptPipeFcSim fc =
        if fc = -1 || ((fc >>> 31) &&& 1) = 0 then false else true
    let mdAdoptPipeSrcSim src =
        if src <> -1 then struct ((src >>> 16) + 1, (src &&& 0xFFFF) + 1) else struct (0, 0)
    let mdAdoptDpClkSim lmRaw lnRaw rate =
        let lm = lmRaw &&& 0xFFFFFF
        let ln = lnRaw &&& 0xFFFFFF
        if lmRaw > 0 && lnRaw > 0 && lm > 0 && ln > 0 then
            let clk64 = int64 lm * int64 rate / int64 ln
            if clk64 > 0L && clk64 <= 0x7FFFFFFFL then int clk64 else 0
        else 0
    let mdAdoptFwSim tcRaw = tcRaw <> -1 && ((tcRaw >>> 31) &&& 1) = 1
    let mdHpdDeTcOk tc = tc >= 0 && tc < 6
    let hpdOk =
        not (mdAdoptPipeFcSim -1) && not (mdAdoptPipeFcSim 0) && mdAdoptPipeFcSim 0x82000000 &&
        mdAdoptPipeSrcSim -1 = struct (0, 0) &&
        mdAdoptPipeSrcSim ((1919 <<< 16) ||| 1079) = struct (1920, 1080) &&
        mdAdoptDpClkSim -1 0x80000 540000 = 0 &&
        mdAdoptDpClkSim 0x10000 0x01000000 540000 = 0 && // masked ln=0 must not divide by zero
        mdAdoptDpClkSim 0x23333 0x80000 540000 = 148499 && // would overflow int32 before int64 fix
        not (mdAdoptFwSim -1) && mdAdoptFwSim 0x80000000 &&
        not (mdHpdDeTcOk -1) && not (mdHpdDeTcOk 6) && mdHpdDeTcOk 0

    // 5. intel_dp mirrors: mdPickSstLinkAfter lanes=0 non-loop & mdAdjust clamp.
    let mdPickSstLinkAfterSim clk maxRate maxLanes rate lanes =
        if maxRate <= 0 || maxLanes <= 0 then struct (0, 0)
        else
            let rates = [| 162000; 216000; 243000; 270000; 324000; 432000; 540000; 810000 |]
            let rateOk r = r = 162000 || r = 270000 || r = 540000 || r = 810000
            let fits c r l = c > 0 && r > 0 && l > 0 && int64 c * 3L <= int64 r * int64 l
            let mutable outR = 0
            let mutable outL = 0
            let mutable i = 0
            while outR = 0 && i < rates.Length && rates.[i] <= maxRate do
                let r = rates.[i]
                if r >= rate && rateOk r then
                    let mutable l = if r = rate then (if lanes > 0 then lanes * 2 else 1) else 1
                    while outR = 0 && l <= maxLanes do
                        if fits clk r l then
                            outR <- r
                            outL <- l
                        l <- l * 2
                i <- i + 1
            struct (outR, outL)
    let mdAdjustCount lanes = if lanes < 0 then 0 elif lanes > 4 then 4 else lanes
    let dpOk =
        mdPickSstLinkAfterSim 148500 540000 4 270000 0 = struct (270000, 2) &&
        mdPickSstLinkAfterSim 148500 540000 0 270000 0 = struct (0, 0) &&
        mdPickSstLinkAfterSim 148500 0 4 0 0 = struct (0, 0) &&
        mdAdjustCount 8 = 4 && mdAdjustCount 2 = 2

    // 6. intel_dpaux & intel_vbt mirrors: int32 overflow guards & signed RVDA/RVDS.
    let mdGmbusDstOk dst edidMax = dst >= 0 && dst <= edidMax - 128
    let vbtCheckOverflowOk vbtSize bdbOff = vbtSize >= 0x30 && bdbOff >= 0x30 && bdbOff <= vbtSize - 0x16
    let vbtLocateUseRvda (oprPhys: int64) (isRel: bool) (rvda: int64) (rvds: int) =
        rvda > 0L && rvds > 0 && (not isRel || oprPhys <= 0x7FFFFFFFFFFFFFFFL - rvda)
    let auxVbtOk =
        not (mdGmbusDstOk 0x7FFFFF80 1024) &&
        not (mdGmbusDstOk 900 1024) &&
        mdGmbusDstOk 896 1024 &&
        not (vbtCheckOverflowOk 0x100 0x7FFFFFF0) &&
        vbtCheckOverflowOk 0x46 0x30 &&
        not (vbtLocateUseRvda 0x1000L true 0x2000L -16) &&
        not (vbtLocateUseRvda 0x1000L true -1L 0x100) &&
        not (vbtLocateUseRvda 0x7FFFFFFFFFFFF000L true 0x2000L 0x100) &&
        vbtLocateUseRvda 0x1000L true 0x2000L 0x100

    // 7. intel_disp, intel_audio & intel_modeset mirrors.
    let mdCdclkPllArgsOk ratio refKHz = ratio > 0 && refKHz > 0
    let adCtaBlocks edidLen edidMax = (min edidMax edidLen) / 128
    let mdDpAudioLinkCheckSlotOk s slots p = s >= 0 && s < slots && p >= 0 && p < 4
    let miscOk =
        not (mdCdclkPllArgsOk 0 24000) && not (mdCdclkPllArgsOk -1 24000) &&
        not (mdCdclkPllArgsOk 16 0) && mdCdclkPllArgsOk 16 24000 &&
        adCtaBlocks 4096 1024 = 8 && adCtaBlocks 256 1024 = 2 &&
        not (mdDpAudioLinkCheckSlotOk -1 4 0) && not (mdDpAudioLinkCheckSlotOk 4 4 0) &&
        mdDpAudioLinkCheckSlotOk 1 4 0

    wrpllOk && tcOk && pllOk && hpdOk && dpOk && auxVbtOk && miscOk

let main () =
    let bank = Array.zeroCreate<int> (0xC8000 / 4)
    let clear () =
        for i = 0 to bank.Length - 1 do bank.[i] <- 0
    let mutable result = 42
    for port = 0 to 3 do
        for fault = 0 to 22 do
            if result = 42 then
                if not (checkPipe bank port fault) then result <- 100 + port * 30 + fault
                clear ()
    // 6 bpc + spatial dithering across all ports (DDI A..D).
    if result = 42 then
        for port = 0 to 3 do
            if result = 42 then
                let struct (ok6, _, pm6, msa6, dm6, lm6) = checkPipeBpc bank port 6 true 148500 1920 1080 2200 1125 2
                clear ()
                let struct (ok6n, _, pm6n, msa6n, _, _) = checkPipeBpc bank port 6 false 148500 1920 1080 2200 1125 2
                clear ()
                let struct (ok8, _, pm8, msa8, dm8, lm8) = checkPipeBpc bank port 8 false 148500 1920 1080 2200 1125 2
                clear ()
                if not (ok6 && pm6 = 0x50 && msa6 = 0x01 && ok6n && pm6n = 0x40 && msa6n = 0x01 &&
                        ok8 && pm8 = 0 && msa8 = 0x21 && dm6 < dm8 && lm6 = lm8) then
                    result <- 300 + port
    // Invalid bpc values must be rejected with zero register writes.
    if result = 42 then
        for badBpc in [| 0; 5; 7; 10; 12 |] do
            if result = 42 then
                let struct (ok, writes, _, _, _, _) = checkPipeBpc bank 0 badBpc false 148500 1920 1080 2200 1125 2
                clear ()
                if ok || writes <> 0 then result <- 320 + badBpc
    // Bandwidth edge: 100 MHz on 1-lane HBR (270 MHz) fits at 6 bpc (18 bpp) but not 8 bpc (24 bpp).
    if result = 42 then
        let struct (ok8, w8, _, _, _, _) = checkPipeBpc bank 0 8 false 100000 1280 720 1600 1040 1
        clear ()
        let struct (ok6, _, pm6, msa6, _, _) = checkPipeBpc bank 0 6 true 100000 1280 720 1600 1040 1
        clear ()
        if ok8 || w8 <> 0 || not ok6 || pm6 <> 0x50 || msa6 <> 0x01 then result <- 340
    if result = 42 && not (checkSklDpll ()) then result <- 350
    if result = 42 && not (checkSklDdbWm ()) then result <- 360
    if result = 42 && not (checkSklDdbPartition ()) then result <- 370
    if result = 42 && not (checkSklCdclk ()) then result <- 380
    if result = 42 && not (checkSklBufTrans bank) then result <- 390
    if result = 42 && not (checkSklCdclkWa1183 bank) then result <- 400
    if result = 42 && not (checkKblBufTrans bank) then result <- 410
    if result = 42 && not (checkDualPipeModeset bank) then result <- 420
    if result = 42 && not (checkEdpTransAndVco ()) then result <- 430
    if result = 42 && not (checkDpTpAndDdiBuf ()) then result <- 440
    if result = 42 && not (checkGen9Wave7Guards ()) then result <- 450
    if result = 42 && not (checkGen9Wave8 bank) then result <- 460
    if result = 42 && not (checkGen9Wave9 ()) then result <- 470
    if result = 42 && not (checkGen9Wave10 ()) then result <- 480
    if result = 42 && not (checkGen9Wave11 ()) then result <- 490
    if result = 42 && not (checkGen9Wave12 ()) then result <- 500
    if result = 42 && not (checkGen9Wave13 ()) then result <- 510
    if result = 42 && not (checkGen9Wave14 ()) then result <- 520
    if result = 42 && not (checkGen9Wave15 ()) then result <- 530
    if result = 42 && not (checkGen9Wave16 ()) then result <- 540
    if result = 42 && not (checkGen9Wave17 ()) then result <- 550
    if result = 42 && not (checkGen9Wave18 ()) then result <- 560
    if result = 42 && not (checkGen9Wave19 ()) then result <- 570
    if result = 42 && not (checkGen9Wave20 ()) then result <- 580
    if result = 42 && not (checkGen9Wave21 ()) then result <- 590
    if result = 42 && not (checkGen9Wave22 ()) then result <- 600
    if result = 42 && not (checkGen9Wave23 ()) then result <- 610
    if result = 42 && not (checkGen9Wave24 ()) then result <- 620
    if result = 42 && not (checkGen9Wave25 ()) then result <- 630
    if result = 42 && not (checkGen9Wave26 ()) then result <- 640
    if result = 42 && not (checkGen9Wave27 ()) then result <- 650
    if result = 42 && not (checkGen9Wave28 ()) then result <- 660
    if result = 42 && not (checkGen9Wave29 ()) then result <- 670
    if result = 42 && not (checkGen9Wave30 ()) then result <- 680
    if result = 42 && not (checkGen9Wave31 ()) then result <- 690
    result
