// tools/build/b path rbtc -> rbtc --run --entry main os/intel_scanout.fs scripts/IntelPipeChecks.fs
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
    result
