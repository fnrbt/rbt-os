/// Display sinks: panel/monitor timings, EDID 1.4 generation and the DP link
/// capabilities each sink advertises in its DPCD.
///
///   --edid-mode NAME       eDP panel (default 1024x768: the original fake
///                          EDID, byte-identical)
///   --ext-sink dp:NAME     external DP monitor on DDI TC3 (HPD + AUX USBC3)
///
/// NAME is WxH or WxH@60 from the preset tables below.  Timings are the
/// usual ones for such parts: CVT reduced blanking for panels (what eDP
/// panels ship), CEA-861 / DMT for monitors.
module FakeGpu.Edid

open System

type Timing =
    { HActive: int; HFront: int; HSync: int; HBack: int
      VActive: int; VFront: int; VSync: int; VBack: int
      ClockKHz: int
      HSyncPos: bool; VSyncPos: bool
      /// Physical size (mm) reported in the DTD / EDID.
      WidthMm: int; HeightMm: int }
    member t.HTotal = t.HActive + t.HFront + t.HSync + t.HBack
    member t.VTotal = t.VActive + t.VFront + t.VSync + t.VBack
    member t.RefreshHz = float t.ClockKHz * 1000.0 / (float t.HTotal * float t.VTotal)

type SinkSpec =
    { Name: string
      /// "edp", "dp" or "hdmi".
      Kind: string
      Timing: Timing
      /// DPCD MAX_LINK_RATE (0x06 RBR, 0x0A HBR, 0x14 HBR2, 0x1E HBR3).
      MaxLinkRate: byte
      MaxLanes: int
      /// The EDID the sink returns.
      Edid: byte[]
      /// Every timing the EDID offers (preferred first); used to recognise
      /// the mode a source drives (HDMI has no link M/N).
      Modes: Timing list
      /// HDMI: max TMDS character rate the sink accepts (kHz; 340000 for
      /// HDMI 1.4 sinks, the HF-VSDB value for HDMI 2.0 ones) and whether it
      /// has an SCDC (HDMI 2.0 status and control channel at DDC 0x54).
      MaxTmdsKHz: int
      Scdc: bool }

/// The original fake eDP EDID (EDID 1.3, 1024x768@60 DMT, 65 MHz).
let LegacyEdid : byte[] =
    [| 0x00uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0x00uy
       0x31uy; 0xD8uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
       0x05uy; 0x16uy; 0x01uy; 0x03uy; 0x80uy; 0x10uy; 0x09uy; 0x78uy
       0x0Auy; 0xEEuy; 0x91uy; 0xA3uy; 0x54uy; 0x4Cuy; 0x99uy; 0x26uy
       0x0Fuy; 0x50uy; 0x54uy; 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x01uy
       0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy
       0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x01uy; 0x64uy; 0x19uy
       0x00uy; 0x40uy; 0x41uy; 0x00uy; 0x26uy; 0x30uy; 0x18uy; 0x88uy
       0x36uy; 0x00uy; 0xA0uy; 0x5Auy; 0x00uy; 0x00uy; 0x00uy; 0x18uy
       0x00uy; 0x00uy; 0x00uy; 0xFCuy; 0x00uy; 0x46uy; 0x53uy; 0x43uy
       0x20uy; 0x49uy; 0x6Euy; 0x74uy; 0x65uy; 0x6Cuy; 0x0Auy; 0x20uy
       0x20uy; 0x00uy; 0x00uy; 0x00uy; 0xFDuy; 0x00uy; 0x3Buy; 0x3Duy
       0x1Euy; 0x46uy; 0x0Fuy; 0x00uy; 0x0Auy; 0x20uy; 0x20uy; 0x20uy
       0x20uy; 0x20uy; 0x20uy; 0x00uy; 0x00uy; 0x00uy; 0x10uy; 0x00uy
       0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
       0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x43uy |]

let private t ha hf hs hb va vf vs vb clk hp vp wmm hmm =
    { HActive = ha; HFront = hf; HSync = hs; HBack = hb
      VActive = va; VFront = vf; VSync = vs; VBack = vb
      ClockKHz = clk; HSyncPos = hp; VSyncPos = vp; WidthMm = wmm; HeightMm = hmm }

/// eDP panels: (name, timing, max link rate, lanes).  Link configs are what
/// such panels typically advertise; each leaves headroom for 24 bpp:
///   1366x768  72.3 MHz  -> 1.7 Gbps  on HBR  x2 (4.3 Gbps)
///   1920x1080 138.5 MHz -> 3.3 Gbps  on HBR2 x2 (8.6 Gbps)
///   2560x1600 268.5 MHz -> 6.4 Gbps  on HBR2 x4 (17.3 Gbps)
///   3840x2160 533.3 MHz -> 12.8 Gbps on HBR3 x4 (25.9 Gbps); needs CDCLK
///                          above the 180 MHz boot clock (2 pixels/clock)
let panelPresets =
    [ "1366x768", t 1366 48 32 80 768 3 5 14 72330 true false 344 194, 0x0Auy, 2
      "1920x1080", t 1920 48 32 80 1080 3 5 23 138500 true false 344 194, 0x14uy, 2
      "2560x1600", t 2560 48 32 80 1600 3 6 37 268500 true false 345 215, 0x14uy, 4
      "3840x2160", t 3840 48 32 80 2160 3 5 54 533250 true false 344 194, 0x1Euy, 4 ]

/// External monitors: CEA-861 / DMT timings, HBR2 x4 sinks.
let monitorPresets =
    [ "1920x1080", t 1920 88 44 148 1080 4 5 36 148500 true true 531 299
      "1280x720", t 1280 110 40 220 720 5 5 20 74250 true true 531 299
      "2560x1440", t 2560 48 32 80 1440 3 5 33 241500 true false 597 336
      "1024x768", t 1024 24 136 160 768 3 6 29 65000 false false 304 228 ]

let private dtd (tm: Timing) : byte[] =
    let hb = tm.HTotal - tm.HActive
    let vb = tm.VTotal - tm.VActive
    let clk = tm.ClockKHz / 10
    [| byte clk; byte (clk >>> 8)
       byte tm.HActive; byte hb; byte (((tm.HActive >>> 8) <<< 4) ||| ((hb >>> 8) &&& 0xF))
       byte tm.VActive; byte vb; byte (((tm.VActive >>> 8) <<< 4) ||| ((vb >>> 8) &&& 0xF))
       byte tm.HFront; byte tm.HSync; byte (((tm.VFront &&& 0xF) <<< 4) ||| (tm.VSync &&& 0xF))
       byte ((((tm.HFront >>> 8) &&& 3) <<< 6) ||| (((tm.HSync >>> 8) &&& 3) <<< 4)
             ||| (((tm.VFront >>> 4) &&& 3) <<< 2) ||| ((tm.VSync >>> 4) &&& 3))
       byte tm.WidthMm; byte tm.HeightMm; byte (((tm.WidthMm >>> 8) <<< 4) ||| ((tm.HeightMm >>> 8) &&& 0xF))
       0uy; 0uy
       byte (0x18 ||| (if tm.VSyncPos then 0x04 else 0) ||| (if tm.HSyncPos then 0x02 else 0)) |]

let private textDescriptor (tag: byte) (text: string) =
    let body = Array.create 13 0x20uy
    let s = Text.Encoding.ASCII.GetBytes(text + "\n")
    Array.blit s 0 body 0 (min 13 s.Length)
    Array.append [| 0uy; 0uy; 0uy; tag; 0uy |] body

/// Range limits (0xFD): vertical 50..76 Hz, horizontal 30..(line rate+10) kHz.
let private rangeLimits (tm: Timing) =
    let hk = tm.ClockKHz / tm.HTotal
    let maxClk10 = (tm.ClockKHz + 9999) / 10000 + 1
    Array.append [| 0uy; 0uy; 0uy; 0xFDuy; 0uy; 50uy; 76uy; 30uy; byte (min 255 (hk + 10)); byte maxClk10; 0uy |]
                 [| 0x0Auy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy |]

let private dummyDescriptor = Array.append [| 0uy; 0uy; 0uy; 0x10uy |] (Array.zeroCreate 14)

/// EDID 1.4 base block, DisplayPort 8 bpc input, one preferred DTD.
let build (tm: Timing) (product: int) (name: string) (panel: bool) : byte[] =
    let e = Array.zeroCreate<byte> 128
    Array.blit [| 0x00uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0x00uy |] 0 e 0 8
    e.[8] <- 0x18uy; e.[9] <- 0x63uy                    // "FSC"
    e.[10] <- byte product; e.[11] <- byte (product >>> 8)
    e.[12] <- 0x01uy                                    // serial
    e.[16] <- 1uy; e.[17] <- 32uy                       // week 1, 2022
    e.[18] <- 1uy; e.[19] <- 4uy                        // EDID 1.4
    e.[20] <- 0xA5uy                                    // digital, 8 bpc, DisplayPort
    e.[21] <- byte ((tm.WidthMm + 5) / 10); e.[22] <- byte ((tm.HeightMm + 5) / 10)
    e.[23] <- 0x78uy                                    // gamma 2.2
    e.[24] <- 0x0Auy                                    // RGB 4:4:4, preferred = native
    Array.blit LegacyEdid 25 e 25 10                    // chromaticity
    for i in 38 .. 53 do e.[i] <- 0x01uy                // no standard timings
    Array.blit (dtd tm) 0 e 54 18
    Array.blit (textDescriptor 0xFCuy name) 0 e 72 18
    Array.blit (if panel then textDescriptor 0xFEuy "FSC eDP" else rangeLimits tm) 0 e 90 18
    Array.blit dummyDescriptor 0 e 108 18
    e.[127] <- byte ((256 - (Array.sumBy int e.[0..126] % 256)) % 256)
    e

let private parseName (text: string) =
    let s = text.Trim().ToLowerInvariant()
    let s = if s.EndsWith "@60" then s.Substring(0, s.Length - 3) else s
    s

/// eDP panel for --edid-mode (None = the legacy 1024x768 panel).
let rec panel (mode: string option) : SinkSpec =
    match mode with
    | None -> { Name = "1024x768"; Kind = "edp"; Timing = t 1024 24 136 160 768 3 6 29 65000 false false 256 144
                MaxLinkRate = 0x0Auy; MaxLanes = 4; Edid = LegacyEdid
                Modes = [ t 1024 24 136 160 768 3 6 29 65000 false false 256 144 ]; MaxTmdsKHz = 0; Scdc = false }
    | Some m when parseName m = "1024x768" -> panel None
    | Some m ->
        let key = parseName m
        match panelPresets |> List.tryFind (fun (n, _, _, _) -> n = key) with
        | Some(n, tm, rate, lanes) ->
            { Name = n; Kind = "edp"; Timing = tm; MaxLinkRate = rate; MaxLanes = lanes
              Edid = build tm (0x1000 + tm.HActive) ("FSC eDP " + n) true
              Modes = [ tm ]; MaxTmdsKHz = 0; Scdc = false }
        | None ->
            let names = "1024x768" :: (panelPresets |> List.map (fun (n, _, _, _) -> n))
            failwith ("--edid-mode " + m + ": unknown panel (one of " + String.Join(", ", names) + ", optional @60)")

/// CTA audio: Audio Data Block (LPCM 2 ch, 32/44.1/48 kHz, 16/20/24 bit) and
/// Speaker Allocation Data Block (FL/FR), as monitors with speakers or an
/// audio-out jack carry; with byte 3 "basic audio" i915 enables audio.
let audioBlocks = [| 0x23uy; 0x09uy; 0x07uy; 0x07uy; 0x83uy; 0x01uy; 0x00uy; 0x00uy |]

/// CEA-861 VIC of a monitor preset (for the HDMI video data block).
let private cvic (tm: Timing) =
    match tm.HActive, tm.VActive, tm.ClockKHz with
    | 1920, 1080, 148500 -> 16
    | 1280, 720, 74250 -> 4
    | _ -> 0

/// HDMI EDID: base block (input = HDMI-a, 8 bpc) + CEA-861 extension with a
/// video data block and the HDMI vendor-specific data block (OUI 00-0C-03,
/// physical address 1.0.0.0), so the sink is HDMI rather than DVI, plus
/// the audio blocks (2 ch LPCM).
let buildHdmi (tm: Timing) (product: int) (name: string) : byte[] =
    let b = build tm product name false
    b.[20] <- 0xA2uy                                    // digital, 8 bpc, HDMI-a
    b.[126] <- 1uy                                      // one extension
    b.[127] <- 0uy
    b.[127] <- byte ((256 - (Array.sumBy int b.[0..126] % 256)) % 256)
    let c = Array.zeroCreate<byte> 128
    let vic = cvic tm
    let vdb = if vic > 0 then [| 0x41uy; byte (0x80 ||| vic) |] else [||]
    let vsdb = [| 0x65uy; 0x03uy; 0x0Cuy; 0x00uy; 0x10uy; 0x00uy |]
    let blocks = Array.concat [ vdb; vsdb; audioBlocks ]
    c.[0] <- 0x02uy; c.[1] <- 0x03uy
    c.[2] <- byte (4 + blocks.Length)                   // no DTDs in the extension
    c.[3] <- 0x40uy                                     // basic audio; no YCbCr
    Array.blit blocks 0 c 4 blocks.Length
    c.[127] <- byte ((256 - (Array.sumBy int c.[0..126] % 256)) % 256)
    Array.append b c

// ------------------------------------------------ 4K monitors ----

/// CTA-861 timings (VIC: timing).
let ctaTimings =
    [ 97, t 3840 176 88 296 2160 8 10 72 594000 true true 597 336     // 3840x2160p60
      95, t 3840 176 88 296 2160 8 10 72 297000 true true 597 336     // 3840x2160p30
      16, t 1920 88 44 148 1080 4 5 36 148500 true true 597 336       // 1920x1080p60
      4, t 1280 110 40 220 720 5 5 20 74250 true true 597 336 ]       // 1280x720p60

/// DMT timings behind EDID established timings I/II (640x480, 800x600, 1024x768 @60).
let dmtEstablished =
    [ t 640 16 96 48 480 10 2 33 25175 false false 597 336
      t 800 40 128 88 600 1 4 23 40000 true true 597 336
      t 1024 24 136 160 768 3 6 29 65000 false false 597 336 ]

let private checksum (b: byte[]) = b.[127] <- byte ((256 - (Array.sumBy int b.[0..126] % 256)) % 256)

/// A 27" 4K60 monitor EDID, laid out like a typical one: EDID 1.4 base block
/// (preferred 3840x2160@60 DTD, 1920x1080 / 1280x720 standard timings,
/// 640x480/800x600/1024x768 established, range limits 24-75 Hz / up to
/// 600 MHz, name) + a CTA-861 extension (VDB 97 95 16 4; for HDMI the HDMI
/// VSDB with Max_TMDS_Clock 340 MHz and the HDMI Forum HF-VSDB with
/// Max_TMDS_Character_Rate 600 MHz, SCDC_Present and LTE_340Mcsc_scramble).
let build4k (kind: string) (product: int) (name: string) : byte[] =
    let native = snd ctaTimings.Head
    let b = build native product name false
    b.[20] <- (if kind = "hdmi" then 0xA2uy else 0xA5uy)  // 8 bpc, HDMI-a / DisplayPort
    b.[35] <- 0x21uy                                    // established I: 640x480@60, 800x600@60
    b.[36] <- 0x08uy                                    // established II: 1024x768@60
    // standard timings: 1920x1080@60, 1280x720@60 (16:9)
    b.[38] <- byte (1920 / 8 - 31); b.[39] <- 0xC0uy
    b.[40] <- byte (1280 / 8 - 31); b.[41] <- 0xC0uy
    // range limits: 24-75 Hz, 15-136 kHz, 600 MHz, no extended timing info
    Array.blit (Array.append [| 0uy; 0uy; 0uy; 0xFDuy; 0uy; 24uy; 75uy; 15uy; 136uy; 60uy; 0uy |]
                             [| 0x0Auy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy |]) 0 b 90 18
    b.[126] <- 1uy
    checksum b
    let c = Array.zeroCreate<byte> 128
    let vdb = [| 0x44uy; 97uy; 95uy; 16uy; 4uy |]
    let hdmiVsdb = [| 0x67uy; 0x03uy; 0x0Cuy; 0x00uy; 0x10uy; 0x00uy; 0x00uy; byte (340 / 5) |]
    let hfVsdb = [| 0x67uy; 0xD8uy; 0x5Duy; 0xC4uy; 0x01uy; byte (600 / 5); 0x88uy; 0x00uy |]  // SCDC_Present | LTE_340Mcsc_scramble
    let blocks = if kind = "hdmi" then Array.concat [ vdb; audioBlocks; hdmiVsdb; hfVsdb ] else Array.append vdb audioBlocks
    c.[0] <- 0x02uy; c.[1] <- 0x03uy
    c.[2] <- byte (4 + blocks.Length)
    c.[3] <- 0x40uy                                     // basic audio
    Array.blit blocks 0 c 4 blocks.Length
    checksum c
    Array.append b c

/// A DP monitor with speakers (or an audio-out jack): the base block plus a
/// CTA-861 extension carrying only basic audio (byte 3) and the audio blocks.
/// DP needs no HDMI VSDB; i915 reads the ELD from these blocks.
let buildDpAudio (tm: Timing) (product: int) (name: string) : byte[] =
    let b = build tm product name false
    b.[126] <- 1uy
    checksum b
    let c = Array.zeroCreate<byte> 128
    c.[0] <- 0x02uy; c.[1] <- 0x03uy
    c.[2] <- byte (4 + audioBlocks.Length)
    c.[3] <- 0x40uy                                     // basic audio
    Array.blit audioBlocks 0 c 4 audioBlocks.Length
    checksum c
    Array.append b c

/// The downstream ports of an MST branch spec "A+[B+C]+-": split on the
/// '+' outside brackets.  "[...]" is another branch (a hub daisy-chained
/// behind that port), "-" or "" an empty port.
let mstPorts (mode: string) =
    let out = ResizeArray<string>()
    let cur = Text.StringBuilder()
    let mutable depth = 0
    for c in mode do
        if c = '[' then depth <- depth + 1
        elif c = ']' then depth <- depth - 1
        if depth < 0 then failwith ("unbalanced ']' in MST spec " + mode)
        if c = '+' && depth = 0 then
            out.Add(cur.ToString().Trim())
            cur.Clear() |> ignore
        else cur.Append c |> ignore
    if depth <> 0 then failwith ("unbalanced '[' in MST spec " + mode)
    out.Add(cur.ToString().Trim())
    out.ToArray()

/// "[B+C]" -> Some "B+C" (a hub), else None.
let mstHub (port: string) =
    if port.StartsWith "[" && port.EndsWith "]" then Some(port.Substring(1, port.Length - 2)) else None

/// External sink for --ext-sink KIND:MODE, KIND = dp (default) or hdmi.
let rec external (spec: string) : SinkSpec =
    let kind, mode =
        match spec.IndexOf ':' with
        | -1 -> "dp", spec
        | i -> spec.Substring(0, i).ToLowerInvariant(), spec.Substring(i + 1)
    if kind = "mst" then
        // An MST dock: MODE+MODE+... per downstream port ("-" = nothing
        // plugged in, "[...]" = another MST hub behind that port); the
        // receiver itself is a DP 1.2 HBR2 x4 branch.
        let ports = mstPorts mode
        if ports.Length = 0 || ports.Length > 15 then failwith ("--ext-sink " + spec + ": 1..15 ports")
        let monitor (m: string) =
            match mstHub m with
            | Some inner -> external ("mst:" + inner)
            | None -> external ("dp:" + m)
        let first =
            match ports |> Array.tryFind (fun m -> m <> "-" && m <> "") with
            | Some m -> monitor m
            | None -> external "dp:1920x1080"
        for m in ports do if m <> "-" && m <> "" then monitor m |> ignore     // validate
        { first with Name = String.Join("+", ports); Kind = "mst"; MaxLinkRate = 0x14uy; MaxLanes = 4 }
    else
    if kind <> "dp" && kind <> "hdmi" then failwith ("--ext-sink " + spec + ": kind must be dp, hdmi or mst")
    // MODE-audio: a monitor with speakers (CTA audio blocks).  HDMI and 4K
    // presets carry them already; DP presets get a CTA extension.
    let key0 = parseName mode
    let audio = key0.EndsWith "-audio"
    let key = if audio then key0.Substring(0, key0.Length - 6) else key0
    let key = parseName key
    let tag = if audio then "-audio" else ""
    match monitorPresets |> List.tryFind (fun (n, _) -> n = key) with
    | _ when key = "3840x2160" ->
        let tm = snd ctaTimings.Head
        { Name = key + tag; Kind = kind; Timing = tm; MaxLinkRate = 0x14uy; MaxLanes = 4
          Edid = build4k kind ((if kind = "hdmi" then 0x3000 else 0x2000) + 3840) ((if kind = "hdmi" then "FSC HDMI " else "FSC DP ") + "4K")
          Modes = (ctaTimings |> List.map snd) @ dmtEstablished
          MaxTmdsKHz = (if kind = "hdmi" then 600000 else 0); Scdc = (kind = "hdmi") }
    | Some(n, tm) ->
        { Name = n + tag; Kind = kind; Timing = tm; MaxLinkRate = 0x14uy; MaxLanes = 4
          Edid =
            if kind = "hdmi" then buildHdmi tm (0x3000 + tm.HActive) ("FSC HDMI " + n)
            elif audio then buildDpAudio tm (0x2400 + tm.HActive) ("FSC DP " + n + " A")
            else build tm (0x2000 + tm.HActive) ("FSC DP " + n) false
          Modes = [ tm ]
          MaxTmdsKHz = (if kind = "hdmi" then 340000 else 0); Scdc = false }
    | None ->
        failwith ("--ext-sink " + spec + ": unknown mode (one of "
                  + String.Join(", ", (monitorPresets |> List.map fst) @ [ "3840x2160" ]) + ", optional @60 and -audio)")
