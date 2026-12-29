module Actor

open IntelDisplayWire

let private validAxis a total =
    let active = field a 0 0x3ffff
    let first = field a 18 0x3ffff
    let last = field a 36 0x3ffff
    active > 0 && active <= first && first < last && last <= total

// The host retains raw register timings. The provider owns the mode set,
// including duplicate coalescing, preferred flags and ranking keys.
let private commit (modes: int64[]) (counts: int[]) slot h v size request =
    let n = field request 35 31
    let clock = int request
    let flags = field request 32 7
    if n = 0 then counts.[slot] <- 0
    if n <> counts.[slot] || clock <= 0 || not (validAxis h (field size 0 0x3ffff)) ||
       not (validAxis v (field size 18 0x3ffff)) then 0
    else
        let active = dimensions (field h 0 0x3ffff) (field v 0 0x3ffff)
        let mutable i = 0
        let mutable p = slot * maxModes * 3
        while i < n && (int modes.[p] <> clock || modes.[p + 1] <> active || modes.[p + 2] <> size) do
            p <- p + 3
            i <- i + 1
        if i >= maxModes then 0
        else
            if i = n then
                modes.[p] <- timing clock flags 0
                modes.[p + 1] <- active
                modes.[p + 2] <- size
                counts.[slot] <- n + 1
            elif flags &&& 4 <> 0 then modes.[p] <- modes.[p] ||| (4L <<< 32)
            (i + 1) ||| (field modes.[p] 32 7 <<< 8)

let private width lanes = lanes = 1 || lanes = 2 || lanes = 4
let private fits clock rate lanes = int64 clock * 3L <= int64 rate * int64 lanes
let private standardRate i = if i = 0 then 162000 elif i = 1 then 270000 elif i = 2 then 540000 else 810000

// External SST: least rate then width, continuing strictly after the failed
// tuple. eDP: start at the panel maximum, then reduce rate at fixed width.
let private chooseLink op clock limit lanes previous previousLanes =
    if clock <= 0 || limit <= 0 || lanes < 1 || lanes > 4 then 0
    elif op = edp then
        if width lanes && fits clock limit lanes then link limit lanes else 0
    else
        let mutable found = 0
        let mutable i = 0
        while i < 4 && found = 0 do
            let r = standardRate (if op = edpFallback then 3 - i else i)
            if op = edpFallback then
                if width lanes && r < limit && fits clock r lanes then found <- link r lanes
            elif r >= previous && r <= limit then
                let mutable l = 1
                while l <= lanes && found = 0 do
                    if (r > previous || l > previousLanes) && fits clock r l then found <- link r l
                    l <- l * 2
            i <- i + 1
        found

// An explicit mode is a one-bit eligibility mask. Otherwise the host
// excludes only unsupported PHY table entries. Prefer the first flagged
// DTD (or index 0 if unflagged), else maximum area, then pixel clock.
let private select (modes: int64[]) (counts: int[]) slot request =
    let limit = field request 0 0x1fffff
    let lanes = field request 21 7
    let kind = field request 24 7
    let count = field request 27 31
    let mask = field request 32 0xffffff
    if count <> counts.[slot] || kind < 1 || kind > 4 then 0L
    else
        let start = slot * maxModes * 3
        let mutable preferred = 0
        while preferred < count && field modes.[start + preferred * 3] 32 4 = 0 do
            preferred <- preferred + 1
        if preferred = count then preferred <- 0
        let mutable best = -1
        let mutable area = 0
        let mutable clk = 0
        let mutable config = 0
        let mutable i = 0
        while i < count && best <> preferred do
            let p = start + i * 3
            let clock = int modes.[p]
            let w = field modes.[p + 1] 0 0x3ffff
            let h = field modes.[p + 1] 18 0x3ffff
            if mask &&& (1 <<< i) <> 0 && clock <= 594000 && w <= 5120 && h <= 4096 &&
               (i = preferred || w * h > area || (w * h = area && clock > clk)) then
                let dp = kind = 1 || kind = 4
                let tuple = if dp then chooseLink (if kind = 4 then edp else sst) clock limit lanes 0 0 else 0
                if (dp && tuple <> 0) || (not dp && clock <= limit) then
                    best <- i
                    area <- w * h
                    clk <- clock
                    config <- tuple
            i <- i + 1
        int64 (best + 1) ||| (int64 config <<< 8)

let private laneHealth lanes obs =
    if not (width lanes) then 0
    else
        let mutable bits = 7
        for l = 0 to lanes - 1 do bits <- bits &&& field obs (l * 4) 7
        if bits = 7 && field obs 16 1 = 1 then 3 else bits &&& 1

type private Training = {
    mutable Lanes: int
    mutable Remaining: int
    mutable Same: int
    mutable Levels: int
    mutable Pattern: int
}

let private beginTraining t request =
    t.Lanes <- lanesOf (int request)
    t.Remaining <- if field request 24 255 >= 0x14 then 10 else 80
    t.Same <- 1
    t.Levels <- 0
    t.Pattern <-
        if field request 33 1 <> 0 && rateOf (int request) >= 810000 then 0x50700
        elif field request 32 1 <> 0 then 0x42300
        else 0x12200
    if width t.Lanes && rateOf (int request) > 0 then adjust
    else
        t.Remaining <- 0
        0

// CR -> EQ -> done. Abort on loss of recovery, repeated requests, maximum
// swing without lock, or exhaustion of the phase-specific sample budget.
let private advance t obs =
    let health = laneHealth t.Lanes obs
    let cr = t.Pattern <> 0
    if t.Remaining <= 0 then 0
    elif cr && health <> 0 then
        let result = equalize ||| t.Pattern
        t.Pattern <- 0
        t.Remaining <- 5
        result
    elif not cr && health = 3 then
        t.Remaining <- 0
        trained
    elif t.Remaining = 1 || (not cr && health = 0) || (cr && (t.Same >= 5 || swingOf t.Levels = 3)) then
        t.Remaining <- 0
        0
    else
        let mutable vs = 0
        let mutable pe = 0
        for l = 0 to t.Lanes - 1 do
            let a = field obs (24 + 4 * l) 15
            if a &&& 3 > vs then vs <- a &&& 3
            if a >>> 2 > pe then pe <- a >>> 2
        if vs > 3 - pe then vs <- 3 - pe
        let levels = (vs <<< 2) ||| (pe <<< 4)
        t.Same <- if levels = t.Levels then t.Same + 1 else 1
        t.Levels <- levels
        t.Remaining <- t.Remaining - 1
        adjust ||| levels

// Combo PHY CFGCR0/1. Wa_22010492432: 38.4 MHz is divided by two;
// halve the fraction as well. No actor-supplied register addresses.
let private cfg reference integer fraction qratio qmode kdiv pdiv =
    let frac = if reference = 38400 then (fraction + 1) / 2 else fraction
    let cfg0 = (frac <<< 10) ||| integer
    let cfg1 = (qratio <<< 10) ||| (qmode <<< 9) ||| (kdiv <<< 6) ||| (pdiv <<< 2)
    int64 cfg0 ||| (int64 cfg1 <<< 32)

// icl_dp_combo_pll_{24MHz,19_2MHz}_values
let private dpPll reference rate =
    let ref24 = reference = 24000
    let i = if ref24 then 0x151 else 0x1a5
    let f = if ref24 then 0x4000 else 0x7000
    let j = if ref24 then 0x168 else 0x1c2
    match rate with
    | 540000 -> cfg reference i f 0 0 1 2
    | 270000 -> cfg reference i f 0 0 2 2
    | 162000 -> cfg reference i f 0 0 2 4
    | 324000 -> cfg reference i f 0 0 1 4
    | 216000 -> cfg reference j 0 2 1 2 1
    | 432000 -> cfg reference j 0 0 0 2 1
    | 648000 -> if ref24 then cfg reference 0x195 0 0 0 1 2 else cfg reference 0x1fa 0x2000 0 0 1 2
    | 810000 -> cfg reference i f 0 0 1 1
    | _ -> 0L

// icl_calc_wrpll: put the DCO closest to the middle of [7998,10000] MHz.
let private hdmiPll (dividers: int[]) reference clock =
    let afe = int64 clock * 5L
    let mutable d = 0
    let mutable distance = 2002000L
    for i = 0 to dividers.Length - 1 do
        let dco = afe * int64 dividers.[i]
        if dco >= 7998000L && dco <= 10000000L then
            let delta = if dco > 8999000L then dco - 8999000L else 8999000L - dco
            if delta < distance then
                d <- dividers.[i]
                distance <- delta
    if d = 0 || reference = 0 then 0L
    else
        let refKHz = if reference = 38400 then 19200 else reference
        let dco = int (afe * int64 d * 32768L / int64 refKHz)
        let k = if d = 2 || d = 3 || d = 5 || d = 7 then 1 elif d % 2 = 0 then 2 else 3
        let p = if k = 1 then d elif k = 3 then d / 3 elif d % 4 = 0 then 2 elif d % 6 = 0 then 3 elif d % 5 = 0 then 5 else 7
        let q = d / (p * k)
        let pdiv = if p = 2 then 1 elif p = 3 then 2 elif p = 5 then 4 else 8
        let kdiv = if k = 1 then 1 elif k = 2 then 2 else 4
        cfg reference (dco >>> 15) (dco &&& 0x7fff) q (if q = 1 then 0 else 1) kdiv pdiv

let create () =
    let modes = Array.zeroCreate<int64> (8 * maxModes * 3)
    let counts = Array.zeroCreate<int> 8
    let pending = Array.zeroCreate<int64> 24
    let state = Array.init 8 (fun _ -> { Lanes = 0; Remaining = 0; Same = 0; Levels = 0; Pattern = 0 })
    let dividers =
        [| 2; 4; 6; 8; 10; 12; 14; 16; 18; 20; 24; 28; 30; 32; 36; 40
           42; 44; 48; 50; 52; 54; 56; 60; 64; 66; 68; 70; 72; 76; 78; 80
           84; 88; 90; 92; 96; 98; 100; 102; 3; 5; 7; 9; 15; 21 |]
    fun word ->
        let op = operation word
        let s = connector word
        let v = body word
        let p = s * 3
        let result =
            if op >= horizontal && op <= totals then
                pending.[p + op - horizontal] <- v
                1L
            elif op = addMode then
                let index = commit modes counts s pending.[p] pending.[p + 1] pending.[p + 2] v
                pending.[p] <- 0L
                pending.[p + 1] <- 0L
                pending.[p + 2] <- 0L
                int64 index
            elif op = selectMode then select modes counts s v
            elif op = sst || op = edp || op = edpFallback then
                int64 (chooseLink op (field v 0 0xfffff) (field v 20 0x1fffff) (field v 41 7)
                                  (field v 44 63 * 27000) (field v 50 7))
            elif op = train then int64 (beginTraining state.[s] v)
            elif op = sample then int64 (advance state.[s] v)
            elif op = status then int64 (laneHealth (field v 40 7) v)
            elif op = comboDp then dpPll (field v 0 65535) (int (v >>> 16))
            elif op = comboHdmi then hdmiPll dividers (field v 0 65535) (int (v >>> 16))
            else 0L
        message op s result
