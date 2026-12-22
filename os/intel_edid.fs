[<AutoOpen>]
module IntelEdid

// ============================================================================
// EDID / CTA-861 / DisplayID parsing (track J2), following drm_edid.c:
// detailed timing descriptors in the base block and CTA extensions, CTA short
// video descriptors (a table of the VICs we know), the HDMI VSDB (HDMI vs
// DVI) and HDMI Forum VSDB (max TMDS, SCDC), and DisplayID type I / VII
// detailed timings.  The preferred mode is the first DTD of the base block
// (EDID 1.3+), else a DisplayID timing flagged preferred, else the largest.
// ============================================================================

// Mode record: 10 ints per mode.
let mfClock = 0       // kHz
let mfHact = 1
let mfHss = 2         // hsync start
let mfHse = 3         // hsync end
let mfHtot = 4
let mfVact = 5
let mfVss = 6
let mfVse = 7
let mfVtot = 8
let mfFlags = 9       // bit 0 +hsync, bit 1 +vsync, bit 2 preferred
let mfN = 10
let mdModesMax = 24

let mdModes : int[] = Array.zeroCreate (8 * 24 * 10)
let mdModeCount : int[] = Array.zeroCreate 8
let mdSinkHdmi : int[] = Array.zeroCreate 8       // HDMI VSDB present
let mdSinkMaxTmds : int[] = Array.zeroCreate 8    // kHz, 0 = not stated
let mdSinkScdc : int[] = Array.zeroCreate 8
let mdSinkCta : int[] = Array.zeroCreate 8
let mdSinkYcc : int[] = Array.zeroCreate 8

let mdModeAt (slot: int) (m: int) (f: int) =
    if slot < 0 || slot >= mdModeCount.Length || m < 0 || m >= mdModesMax || f < 0 || f >= mfN then 0
    else mdModes.[(slot * mdModesMax + m) * mfN + f]
let mdModeSet (slot: int) (m: int) (f: int) (v: int) =
    if slot >= 0 && slot < mdModeCount.Length && m >= 0 && m < mdModesMax && f >= 0 && f < mfN then
        mdModes.[(slot * mdModesMax + m) * mfN + f] <- v

// Append a mode unless an identical one is already listed.
let mdModeSame (slot: int) (m: int) (clk: int) (ha: int) (va: int) (ht: int) (vt: int) =
    if mdModeAt slot m mfClock = clk && mdModeAt slot m mfHact = ha && mdModeAt slot m mfVact = va
       && mdModeAt slot m mfHtot = ht && mdModeAt slot m mfVtot = vt then 1 else 0

let mdModeAdd (slot: int) (clk: int) (ha: int) (hss: int) (hse: int) (ht: int)
              (va: int) (vss: int) (vse: int) (vt: int) (flags: int) =
    if slot >= 0 && slot < mdModeCount.Length
       && clk > 0 && ha > 0 && va > 0 && ht > ha && vt > va
       && hss >= ha && hse > hss && hse <= ht && vss >= va && vse > vss && vse <= vt then
        let n = mdModeCount.[slot]
        let mutable dup = 0
        let mutable i = 0
        while i < n do
            if mdModeSame slot i clk ha va ht vt = 1 then
                dup <- 1
                if flags &&& 4 <> 0 then mdModeSet slot i mfFlags ((mdModeAt slot i mfFlags) ||| 4)
            i <- i + 1
        if dup = 0 && n < mdModesMax then
            mdModeSet slot n mfClock clk
            mdModeSet slot n mfHact ha
            mdModeSet slot n mfHss hss
            mdModeSet slot n mfHse hse
            mdModeSet slot n mfHtot ht
            mdModeSet slot n mfVact va
            mdModeSet slot n mfVss vss
            mdModeSet slot n mfVse vse
            mdModeSet slot n mfVtot vt
            mdModeSet slot n mfFlags flags
            mdModeCount.[slot] <- n + 1

let mdE (slot: int) (i: int) = mdEdidAt slot i

// 18-byte detailed timing descriptor at byte offset `o`.
let mdParseDtd (slot: int) (o: int) (pref: int) =
    let clk = ((mdE slot o) ||| ((mdE slot (o + 1)) <<< 8)) * 10
    if clk > 0 then
        let b4 = mdE slot (o + 4)
        let b7 = mdE slot (o + 7)
        let b11 = mdE slot (o + 11)
        let ha = (mdE slot (o + 2)) ||| ((b4 >>> 4) <<< 8)
        let hbl = (mdE slot (o + 3)) ||| ((b4 &&& 0xF) <<< 8)
        let va = (mdE slot (o + 5)) ||| ((b7 >>> 4) <<< 8)
        let vbl = (mdE slot (o + 6)) ||| ((b7 &&& 0xF) <<< 8)
        let hfp = (mdE slot (o + 8)) ||| (((b11 >>> 6) &&& 3) <<< 8)
        let hsw = (mdE slot (o + 9)) ||| (((b11 >>> 4) &&& 3) <<< 8)
        let vfp = ((mdE slot (o + 10)) >>> 4) ||| (((b11 >>> 2) &&& 3) <<< 4)
        let vsw = ((mdE slot (o + 10)) &&& 0xF) ||| ((b11 &&& 3) <<< 4)
        let fl = mdE slot (o + 17)
        let interlaced = (fl >>> 7) &&& 1
        let sep = if (fl &&& 0x18) = 0x18 then 1 else 0
        let hp = if sep = 1 then (fl >>> 1) &&& 1 else 0
        let vp = if sep = 1 then (fl >>> 2) &&& 1 else 0
        if interlaced = 0 then
            mdModeAdd slot clk ha (ha + hfp) (ha + hfp + hsw) (ha + hbl)
                      va (va + vfp) (va + vfp + vsw) (va + vbl) (hp ||| (vp <<< 1) ||| (pref <<< 2))

// CTA-861 VICs we know (progressive only): vic, clock, ha, hfp, hsw, hbp,
// va, vfp, vsw, vbp, flags.
let mdVicTable : int[] =
    [| 1; 25175; 640; 16; 96; 48; 480; 10; 2; 33; 0
       4; 74250; 1280; 110; 40; 220; 720; 5; 5; 20; 3
       16; 148500; 1920; 88; 44; 148; 1080; 4; 5; 36; 3
       31; 148500; 1920; 528; 44; 148; 1080; 4; 5; 36; 3
       34; 74250; 1920; 88; 44; 148; 1080; 4; 5; 36; 3
       95; 297000; 3840; 176; 88; 296; 2160; 8; 10; 72; 3
       97; 594000; 3840; 176; 88; 296; 2160; 8; 10; 72; 3 |]

let mdAddVic (slot: int) (vic: int) =
    let mutable i = 0
    while i < mdVicTable.Length do
        if mdVicTable.[i] = vic then
            let t = mdVicTable
            let ha = t.[i + 2]
            let va = t.[i + 6]
            mdModeAdd slot t.[i + 1] ha (ha + t.[i + 3]) (ha + t.[i + 3] + t.[i + 4]) (ha + t.[i + 3] + t.[i + 4] + t.[i + 5])
                      va (va + t.[i + 7]) (va + t.[i + 7] + t.[i + 8]) (va + t.[i + 7] + t.[i + 8] + t.[i + 9]) t.[i + 10]
        i <- i + 11

// Vendor-specific data block: HDMI 1.4 (00-0C-03) or HDMI Forum (C4-5D-D8).
let mdParseVsdb (slot: int) (o: int) (len: int) =
    if slot >= 0 && slot < mdSinkHdmi.Length && o >= 0 && len >= 3 then
        let oui = (mdE slot (o + 1)) ||| ((mdE slot (o + 2)) <<< 8) ||| ((mdE slot (o + 3)) <<< 16)
        if oui = 0x000C03 then mdSinkHdmi.[slot] <- 1
        if oui = 0xC45DD8 && len >= 6 then
            mdSinkMaxTmds.[slot] <- (mdE slot (o + 5)) * 5000
            mdSinkScdc.[slot] <- ((mdE slot (o + 6)) >>> 7) &&& 1

// CTA extension block at byte offset `b`.
let mdParseCta (slot: int) (b: int) =
    if slot >= 0 && slot < mdSinkCta.Length && b >= 0 then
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
                        let mutable k = 1
                        while k <= len do
                            let svd = mdE slot (o + k)
                            let vic = if svd >= 129 && svd <= 192 then svd &&& 0x7F else svd
                            mdAddVic slot vic
                            k <- k + 1
                    if tag = 3 then mdParseVsdb slot o len
                    o <- o + 1 + len
            // DTDs from offset d up to the checksum.
            let mutable t = dataEnd
            while t + 18 <= b + 127 do
                mdParseDtd slot t 0
                t <- t + 18

// DisplayID type I (0x03, 20 bytes) and type VII (0x22, 20 bytes) timings.
let mdDid16 (slot: int) (o: int) = (mdE slot o) ||| (((mdE slot (o + 1)) &&& 0x7F) <<< 8)
let mdDidW (slot: int) (o: int) = (mdE slot o) ||| ((mdE slot (o + 1)) <<< 8)

let mdAddDid (slot: int) (o: int) (unitKHz: int) =
    let clk = ((mdE slot o) ||| ((mdE slot (o + 1)) <<< 8) ||| ((mdE slot (o + 2)) <<< 16)) + 1
    let pref = ((mdE slot (o + 3)) >>> 7) &&& 1
    let ha = (mdDidW slot (o + 4)) + 1
    let hbl = (mdDidW slot (o + 6)) + 1
    let hfp = (mdDid16 slot (o + 8)) + 1
    let hp = ((mdE slot (o + 9)) >>> 7) &&& 1
    let hsw = (mdDidW slot (o + 10)) + 1
    let va = (mdDidW slot (o + 12)) + 1
    let vbl = (mdDidW slot (o + 14)) + 1
    let vfp = (mdDid16 slot (o + 16)) + 1
    let vp = ((mdE slot (o + 17)) >>> 7) &&& 1
    let vsw = (mdDidW slot (o + 18)) + 1
    let kHz = clk * unitKHz
    mdModeAdd slot kHz ha (ha + hfp) (ha + hfp + hsw) (ha + hbl)
              va (va + vfp) (va + vfp + vsw) (va + vbl) (hp ||| (vp <<< 1) ||| (pref <<< 2))

// DisplayID extension (tag 0x70): section at b+1, data blocks after a
// 5-byte section header.
let mdParseDisplayId (slot: int) (b: int) =
    if slot >= 0 && slot < mdEdidLen.Length && b >= 0 then
        let s = b + 1
        let secLen = mdE slot (s + 1)
        let mutable o = s + 4
        let e = gpuMin (s + 4 + secLen) (b + 127)
        while o + 3 <= e do
            let tag = mdE slot o
            let len = mdE slot (o + 2)
            if o + 3 + len > e then
                o <- e
            else
                if tag = 0x03 || tag = 0x22 then
                    let mutable k = 0
                    while k + 20 <= len do
                        // type I pixel clock unit 10 kHz; type VII 1 kHz
                        mdAddDid slot (o + 3 + k) (if tag = 0x03 then 10 else 1)
                        k <- k + 20
                o <- o + 3 + len

let mdParseEdid (slot: int) =
    if slot >= 0 && slot < mdEdidLen.Length then
        mdModeCount.[slot] <- 0
        mdSinkHdmi.[slot] <- 0
        mdSinkMaxTmds.[slot] <- 0
        mdSinkScdc.[slot] <- 0
        mdSinkCta.[slot] <- 0
        mdSinkYcc.[slot] <- 0
        let edidLen = gpuMin mdEdidMax mdEdidLen.[slot]
        if edidLen >= 128 then
            let mutable d = 0
            while d < 4 do
                mdParseDtd slot (54 + d * 18) (if d = 0 then 1 else 0)
                d <- d + 1
            let mutable blk = 1
            while (blk + 1) * 128 <= edidLen do
                let tag = mdE slot (blk * 128)
                if tag = 0x02 then mdParseCta slot (blk * 128)
                if tag = 0x70 then mdParseDisplayId slot (blk * 128)
                blk <- blk + 1

// Preferred mode index, or -1.
let mdPreferred (slot: int) =
    if slot < 0 || slot >= mdModeCount.Length then -1
    else
    let mutable best = -1
    let mutable i = 0
    while i < mdModeCount.[slot] do
        if best < 0 && (mdModeAt slot i mfFlags) &&& 4 <> 0 then best <- i
        i <- i + 1
    if best < 0 && mdModeCount.[slot] > 0 then best <- 0
    best

let mdRefreshMilliHz (slot: int) (m: int) =
    if slot < 0 || slot >= mdModeCount.Length || m < 0 || m >= mdModeCount.[slot] then 0
    else
    let tot = int64 (mdModeAt slot m mfHtot) * int64 (mdModeAt slot m mfVtot)
    if tot = 0L then 0 else int (int64 (mdModeAt slot m mfClock) * 1000000L / tot)

let mdLogMode (slot: int) (m: int) =
    putd (mdModeAt slot m mfHact)
    putc 120
    putd (mdModeAt slot m mfVact)
    putc 64
    let mhz = mdRefreshMilliHz slot m
    putd (mhz / 1000)
    putc 46
    putd ((mhz % 1000) / 100)
    putS "Hz "
    putd (mdModeAt slot m mfClock)
    putS "kHz"

let mdLogModes (slot: int) =
    if slot >= 0 && slot < mdEdidLen.Length then
        putS "[MODESET] EDID "
        putd mdEdidLen.[slot]
        putS " bytes, "
        putd mdModeCount.[slot]
        putS " modes"
        if mdSinkHdmi.[slot] = 1 then putS ", HDMI" else putS ""
        if mdSinkMaxTmds.[slot] > 0 then
            putS " max TMDS "
            putd mdSinkMaxTmds.[slot]
            putS "kHz"
        if mdSinkScdc.[slot] = 1 then putS " SCDC" else putS ""
        putS ":"
        let mutable i = 0
        while i < mdModeCount.[slot] do
            putc 32
            mdLogMode slot i
            if (mdModeAt slot i mfFlags) &&& 4 <> 0 then putc 42
            i <- i + 1
        nl ()
