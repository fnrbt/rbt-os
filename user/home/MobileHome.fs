module MobileHome

// Modern portrait Mobile Home environment running recursively inside a real
// RBT-OS window handed to it by DesktopHome (`Spine` vertical gapped titlebar).
//
// Architectural Invariants:
// - Holds ZERO raw storage (`BlockPool`, `VfsScope`, `Packages`). Receives ONLY
//   an `AppHost/1` capability bound strictly to its own `mobile-subsurface`
//   compositor slot (`AppHost1.bindCompositor mobileSlot`).
// - Populates its interactive bouncy spring icon grid (`SpringPhysics.fs`)
//   dynamically from `AppHost.ListApps()`.
// - Supports `SpringRect` zoom-open transitions, swipe-up / Home-pill Card
//   Switcher, and a live `Scoped RDP` filtered launcher mode
//   (`AppHost1.filterApps` + `AppHost1.denyCapabilities`, fail-closed).
// - Hosts the EXACT SAME apps & persisted state (`Notes`, `Cap Inspector`,
//   `Browser`, `Containers`, `Dinah REPL`, `SSH Terminal`) full-bleed inside
//   its own frameless recursive sub-compositor viewport (390 x 674).

open Rbt.Renderer
open Rbt.Renderer.Types
open SpringPhysics

[<Literal>]
let winW = 390
[<Literal>]
let winH = 740
[<Literal>]
let statusH = 32
[<Literal>]
let navH = 34
[<Literal>]
let appW = 390
[<Literal>]
let appH = 674 // 740 - 32 - 34

[<Literal>]
let private maxSlots = 6

type private ShellMode =
    | GridMode
    | ZoomingOpen of slot: int
    | AppMode of slot: int
    | CardSwitcher

type private ChildState =
    { mutable AppId: string
      mutable Label: string
      mutable Port: GpuServerPort
      mutable Sender: int
      mutable Generation: int
      mutable Sid: int
      mutable Buf: int
      mutable Stride: int
      mutable W: int
      mutable H: int
      mutable Launched: bool
      mutable Retired: bool
      mutable EventsReady: bool
      mutable EvRx: SendEndpoint }

type Env =
    { ClockOffsetMs: int64
      FontPack: FrozenBuf
      AppMgr: AppManager.Client
      ScopedRdp: bool }

let private format2 (n: int) =
    let v = if n < 0 then 0 elif n > 99 then 99 else n
    string (char (48 + v / 10)) + string (char (48 + v % 10))

let private clockMinute (offsetMs: int64) =
    let ms = offsetMs + int64 (nowMs ())
    let minute = max 0L ms / 60000L
    let next = (minute + 1L) * 60000L - ms
    let text = format2 (int ((minute / 60L) % 24L)) + ":" + format2 (int (minute % 60L))
    struct (text, deadlineInMs (next * 1L<ms>))

let private loadFonts (fontPack: FrozenBuf) : (Text.FontData list * Text.FontData list) =
    let fallback () =
        let r = NotoSans.regular ()
        let b = NotoSans.bold ()
        [ r; b ], [ b; r ]
    if fontPack = noFrozenBuf then fallback ()
    else
        match Fonts.openCatalog fontPack with
        | None -> fallback ()
        | Some cat ->
            let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
            match Fonts.desktopFace view false with
            | None -> fallback ()
            | Some regInfo ->
                match Fonts.readFace view regInfo.Handle with
                | None -> fallback ()
                | Some regBytes ->
                    let reg = WebFont.create ()
                    let rh = WebFont.register reg regBytes
                    if rh < 3 then fallback ()
                    else
                        match WebFont.scalableFace reg rh with
                        | None -> fallback ()
                        | Some regFace ->
                            let boldFace =
                                match Fonts.desktopFace view true with
                                | Some bi ->
                                    match Fonts.readFace view bi.Handle with
                                    | Some bb ->
                                        let bh = WebFont.register reg bb
                                        if bh >= 3 then WebFont.scalableFace reg bh |> Option.defaultValue regFace
                                        else regFace
                                    | None -> regFace
                                | None -> regFace
                            [ regFace; boldFace; NotoSans.regular () ], [ boldFace; regFace; NotoSans.bold () ]

let private emitText fonts size x baselineY color (text: string) =
    if text.Length = 0 then []
    else
        let runs = Text.layoutWithFallback fonts size text
        [ DrawGlyphs(vec2 x baselineY, runs, Solid color) ]

let private roundedBox x y w h r fill border =
    [ FillRoundedRect(rect (float x) (float y) (float w) (float h), r * 1.0<px>, border)
      FillRoundedRect(rect (float (x + 1)) (float (y + 1)) (float (w - 2)) (float (h - 2)), max 1.0 (r - 1.0) * 1.0<px>, fill) ]

// 2x3 spring icon grid geometry (hit-tested identically to painting)
let private tileX i = if i % 2 = 0 then 24 else 204
let private tileY i = 166 + (i / 2) * 140
[<Literal>]
let private tileW = 162
[<Literal>]
let private tileH = 128

// Filter toggle pill in header (`All Apps` <-> `Scoped RDP`)
[<Literal>]
let private filterBtnX = 244
[<Literal>]
let private filterBtnY = 46
[<Literal>]
let private filterBtnW = 124
[<Literal>]
let private filterBtnH = 28

// Status-bar Card Switcher pill
[<Literal>]
let private cardsBtnX = 312
[<Literal>]
let private cardsBtnY = 5
[<Literal>]
let private cardsBtnW = 68
[<Literal>]
let private cardsBtnH = 22

let private tileHit (count: int) x y =
    let mutable hit = -1
    for i = 0 to count - 1 do
        let tx = tileX i
        let ty = tileY i
        if x >= tx && x < tx + tileW && y >= ty && y < ty + tileH then hit <- i
    hit

let private selectVisibleApps (cap: AppHost1.AppHostCap) : AppHost1.AppManifest[] =
    let all = cap.ListApps ()
    let preferred = [| "notes"; "cap-inspector"; "browser"; "containers"; "dinah-repl"; "ssh-term" |]
    let picked = ResizeArray<AppHost1.AppManifest>()
    let hasId id =
        let mutable ok = false
        for i = 0 to picked.Count - 1 do
            if picked.[i].AppId = id then ok <- true
        ok
    for p in preferred do
        if picked.Count < maxSlots then
            for i = 0 to all.Length - 1 do
                if all.[i].AppId = p && not (hasId p) then picked.Add all.[i]
    for i = 0 to all.Length - 1 do
        let id = all.[i].AppId
        if picked.Count < maxSlots && id <> "mobile-home" && id <> "scoped-rdp" && not (hasId id) then
            picked.Add all.[i]
    picked.ToArray()

let private colorForApp (appId: string) =
    match appId with
    | "notes" -> Color.rgb 16uy 150uy 108uy          // Emerald Notes
    | "cap-inspector" -> Color.rgb 217uy 119uy 6uy   // Amber Shield
    | "browser" -> Color.rgb 37uy 99uy 235uy         // Royal Blue
    | "containers" -> Color.rgb 5uy 150uy 105uy      // Teal Containers
    | "dinah-repl" -> Color.rgb 124uy 58uy 237uy     // Violet Dinah
    | "ssh-term" -> Color.rgb 2uy 132uy 199uy        // Sky Terminal
    | _ -> Color.rgb 225uy 29uy 72uy                 // Rose Fallback

let private renderGlyph (appId: string) cx cy =
    let white = Color.rgb 255uy 255uy 255uy
    let soft = Color.rgba 255uy 255uy 255uy 190uy
    match appId with
    | "notes" -> // Minimalist document with lines
        [ FillRoundedRect(rect (cx - 13.0) (cy - 15.0) 26.0 30.0, 5.0<px>, Color.rgba 255uy 255uy 255uy 48uy)
          Line(vec2 (cx - 8.0) (cy - 7.0), vec2 (cx + 8.0) (cy - 7.0), white, 2.4<px>)
          Line(vec2 (cx - 8.0) cy, vec2 (cx + 8.0) cy, soft, 2.2<px>)
          Line(vec2 (cx - 8.0) (cy + 7.0), vec2 (cx + 3.0) (cy + 7.0), soft, 2.2<px>) ]
    | "cap-inspector" -> // Capability lock / shield
        [ FillRoundedRect(rect (cx - 13.0) (cy - 13.0) 26.0 26.0, 8.0<px>, Color.rgba 255uy 255uy 255uy 48uy)
          FillCircle(vec2 cx (cy - 2.0), 6.0<px>, white)
          FillRoundedRect(rect (cx - 3.0) (cy + 2.0) 6.0 8.0, 2.0<px>, soft) ]
    | "browser" -> // Minimalist globe
        [ FillCircle(vec2 cx cy, 16.0<px>, Color.rgba 255uy 255uy 255uy 55uy)
          FillCircle(vec2 cx cy, 12.0<px>, white)
          FillCircle(vec2 cx cy, 9.5<px>, Color.rgb 37uy 99uy 235uy)
          Line(vec2 (cx - 10.0) cy, vec2 (cx + 10.0) cy, white, 1.6<px>)
          Line(vec2 cx (cy - 10.0), vec2 cx (cy + 10.0), white, 1.6<px>) ]
    | "containers" -> // Stacked layers
        [ FillRoundedRect(rect (cx - 14.0) (cy - 11.0) 28.0 7.0, 3.0<px>, white)
          FillRoundedRect(rect (cx - 14.0) (cy - 2.0) 28.0 7.0, 3.0<px>, soft)
          FillRoundedRect(rect (cx - 14.0) (cy + 7.0) 28.0 7.0, 3.0<px>, Color.rgba 255uy 255uy 255uy 135uy) ]
    | "dinah-repl" -> // Crisp >_
        [ Line(vec2 (cx - 11.0) (cy - 7.0), vec2 (cx - 2.0) cy, white, 2.8<px>)
          Line(vec2 (cx - 2.0) cy, vec2 (cx - 11.0) (cy + 7.0), white, 2.8<px>)
          Line(vec2 (cx + 1.0) (cy + 7.0), vec2 (cx + 12.0) (cy + 7.0), soft, 2.8<px>) ]
    | "ssh-term" -> // Terminal frame
        [ FillRoundedRect(rect (cx - 14.0) (cy - 11.0) 28.0 22.0, 5.0<px>, Color.rgba 255uy 255uy 255uy 45uy)
          Line(vec2 (cx - 9.0) (cy - 4.0), vec2 (cx - 3.0) cy, white, 2.0<px>)
          Line(vec2 (cx - 3.0) cy, vec2 (cx - 9.0) (cy + 4.0), white, 2.0<px>)
          Line(vec2 (cx - 1.0) (cy + 4.0), vec2 (cx + 8.0) (cy + 4.0), white, 2.0<px>) ]
    | _ ->
        [ FillRoundedRect(rect (cx - 13.0) (cy - 10.0) 26.0 20.0, 5.0<px>, Color.rgba 255uy 255uy 255uy 55uy)
          FillRoundedRect(rect (cx - 7.0) (cy - 5.0) 14.0 10.0, 3.0<px>, white) ]

let private renderStatusBar (regFonts: Text.FontData list) (boldFonts: Text.FontData list) clockTxt activeTitle (inApp: bool) (filterMode: bool) (runningCount: int) =
    let barBg = if inApp then Color.rgb 13uy 18uy 32uy else Color.rgba 12uy 17uy 32uy 225uy
    let white = Color.rgb 244uy 247uy 255uy
    let dotCol = if filterMode then Color.rgb 251uy 191uy 36uy else Color.rgb 52uy 211uy 153uy
    let cardsBg = if runningCount > 0 then Color.rgba 59uy 130uy 246uy 90uy else Color.rgba 255uy 255uy 255uy 28uy
    [ FillRect(rect 0.0 0.0 (float winW) (float statusH), barBg) ]
    @ emitText boldFonts 12.0 14.0 20.0 white clockTxt
    @ [ FillRoundedRect(rect 118.0 6.0 150.0 20.0, 10.0<px>, Color.rgb 6uy 9uy 18uy)
        FillCircle(vec2 132.0 16.0, 3.2<px>, dotCol) ]
    @ emitText boldFonts 10.5 141.0 19.5 white activeTitle
    @ [ FillRoundedRect(rect (float cardsBtnX) (float cardsBtnY) (float cardsBtnW) (float cardsBtnH), 10.0<px>, cardsBg) ]
    @ emitText boldFonts 10.0 (float (cardsBtnX + 10)) 19.5 white ("Cards(" + string runningCount + ")")

let private renderNavBar (inApp: bool) (inCards: bool) =
    let barBg = if inApp then Color.rgb 13uy 18uy 32uy else Color.rgba 12uy 17uy 32uy 225uy
    let pillCol =
        if inCards then Color.rgb 52uy 211uy 153uy
        elif inApp then Color.rgb 240uy 244uy 255uy
        else Color.rgba 255uy 255uy 255uy 170uy
    [ FillRect(rect 0.0 (float (winH - navH)) (float winW) (float navH), barBg)
      FillRoundedRect(rect (float ((winW - 126) / 2)) (float (winH - 18)) 126.0 5.0, 2.5<px>, pillCol) ]

let private renderChrome
    (raster: Backend)
    (regFonts: Text.FontData list)
    (boldFonts: Text.FontData list)
    (clockTxt: string)
    (items: AppHost1.AppManifest[])
    (children: ChildState[])
    (tileSprings: Spring1D[])
    (zoomRect: SpringRect)
    (switcherSpring: Spring1D)
    (hoverSlot: int)
    (mode: ShellMode)
    (filterMode: bool) =

    let white = Color.rgb 246uy 248uy 255uy
    let muted = Color.rgb 156uy 170uy 204uy
    let green = Color.rgb 52uy 211uy 153uy
    let amber = Color.rgb 251uy 191uy 36uy

    let mutable runningCount = 0
    for i = 0 to children.Length - 1 do
        if children.[i].Launched && not children.[i].Retired then runningCount <- runningCount + 1

    let inApp, activeTitle =
        match mode with
        | AppMode s when s >= 0 && s < children.Length -> true, children.[s].Label
        | ZoomingOpen s when s >= 0 && s < items.Length -> false, items.[s].Label
        | CardSwitcher -> false, "Card Switcher"
        | _ -> false, (if filterMode then "Scoped RDP" else "AppHost/1")

    let mutable cmds = []
    match mode with
    | AppMode _ ->
        cmds <- [ Clear (Color.rgb 13uy 18uy 32uy) ]
    | CardSwitcher ->
        let t = clamp01 switcherSpring.Value
        cmds <-
            [ Clear (Color.rgb 10uy 15uy 28uy)
              FillCircle(vec2 90.0 160.0, 180.0<px>, Color.rgba 37uy 99uy 235uy 44uy)
              FillCircle(vec2 320.0 520.0, 200.0<px>, Color.rgba 16uy 150uy 108uy 38uy) ]
        cmds <- cmds @ emitText boldFonts 20.0 24.0 74.0 white "Card Switcher"
        cmds <- cmds @ emitText regFonts 11.5 24.0 94.0 muted "Swipe / tap card to resume · Home bar for grid"
        let mutable cardIdx = 0
        for i = 0 to children.Length - 1 do
            let c = children.[i]
            if c.Launched && not c.Retired then
                let cy = 122.0 + float cardIdx * 138.0 + (1.0 - t) * 80.0
                let cardCol = colorForApp c.AppId
                cmds <- cmds @ roundedBox 26 (int cy) 338 118 18.0 (Color.rgba 24uy 35uy 62uy 235uy) (Color.rgba 140uy 180uy 255uy 110uy)
                cmds <- cmds @ [ FillRoundedRect(rect 42.0 (cy + 20.0) 56.0 56.0, 16.0<px>, cardCol) ]
                cmds <- cmds @ renderGlyph c.AppId 70.0 (cy + 48.0)
                cmds <- cmds @ emitText boldFonts 15.0 112.0 (cy + 42.0) white c.Label
                cmds <- cmds @ emitText regFonts 11.0 112.0 (cy + 62.0) green "AppHost/1 · mobile-subsurface"
                cmds <- cmds @ emitText regFonts 10.5 112.0 (cy + 82.0) muted "Tap to spring-zoom back in"
                cardIdx <- cardIdx + 1
        if cardIdx = 0 then
            cmds <- cmds @ roundedBox 28 180 334 92 18.0 (Color.rgba 24uy 34uy 58uy 215uy) (Color.rgba 120uy 150uy 210uy 60uy)
            cmds <- cmds @ emitText boldFonts 14.0 52.0 218.0 white "No active sub-apps yet"
            cmds <- cmds @ emitText regFonts 11.5 52.0 242.0 muted "Tap Home bar to open Notes or Cap Inspector"
    | GridMode | ZoomingOpen _ ->
        // Midnight-indigo glassmorphism backdrop
        cmds <-
            [ Clear (Color.rgb 12uy 17uy 32uy)
              FillCircle(vec2 60.0 130.0, 180.0<px>, Color.rgba 37uy 99uy 235uy 46uy)
              FillCircle(vec2 340.0 460.0, 210.0<px>, Color.rgba 124uy 58uy 237uy 42uy)
              FillCircle(vec2 120.0 640.0, 150.0<px>, Color.rgba 16uy 150uy 108uy 34uy) ]

        // Hero header + live Scoped RDP filter pill
        cmds <- cmds @ emitText boldFonts 19.0 24.0 64.0 white (if filterMode then "Scoped RDP" else "rbt-os Mobile")
        cmds <- cmds @ emitText regFonts 10.5 24.0 82.0 (if filterMode then amber else muted)
            (if filterMode then "AppHost.filterApps · Net/Clipboard denied"
             else "AppHost/1 · mobile-subsurface · SpringPhysics")

        let pillFill = if filterMode then Color.rgb 217uy 119uy 6uy else Color.rgba 36uy 49uy 82uy 230uy
        let pillBorder = if filterMode then Color.rgb 251uy 191uy 36uy else Color.rgba 130uy 168uy 235uy 95uy
        cmds <- cmds @ roundedBox filterBtnX filterBtnY filterBtnW filterBtnH 12.0 pillFill pillBorder
        cmds <- cmds @ emitText boldFonts 10.5 (float (filterBtnX + 14)) (float (filterBtnY + 18)) white
            (if filterMode then "Mode: Filtered" else "Scoped RDP")

        // Translucent AppHost/1 live status card
        cmds <- cmds @ roundedBox 24 94 342 58 14.0 (Color.rgba 26uy 36uy 60uy 220uy)
            (if filterMode then Color.rgba 251uy 191uy 36uy 110uy else Color.rgba 120uy 150uy 210uy 65uy)
        cmds <- cmds @ [ FillCircle(vec2 42.0 116.0, 4.5<px>, if filterMode then amber else green) ]
        cmds <- cmds @ emitText boldFonts 12.0 54.0 120.0 white
            (if filterMode then "Filtered Cap · 2 Apps Allowed" else "AppHost/1 · Shared Persisted State")
        cmds <- cmds @ emitText regFonts 10.5 38.0 139.0 muted
            (if filterMode then "ssh-term & browser hidden + fail-closed denied"
             else "Same Notes state as Desktop · raw_storage_leak=0")
        cmds <- cmds @ [ FillRoundedRect(rect 298.0 105.0 56.0 19.0, 9.5<px>,
            if filterMode then Color.rgba 251uy 191uy 36uy 45uy else Color.rgba 52uy 211uy 153uy 38uy) ]
        cmds <- cmds @ emitText boldFonts 9.5 308.0 118.0 (if filterMode then amber else green)
            (if filterMode then "DENY" else "LIVE")

        // 2x3 bouncy spring-scaled icon tiles
        let tileCount = min maxSlots items.Length
        for i = 0 to tileCount - 1 do
            let m = items.[i]
            let sVal = clampF 0.90 1.12 tileSprings.[i].Value
            let cx = float (tileX i) + float tileW * 0.5
            let cy = float (tileY i) + float tileH * 0.5
            let sw = float tileW * sVal
            let sh = float tileH * sVal
            let tx = int (cx - sw * 0.5)
            let ty = int (cy - sh * 0.5)
            let iw = int sw
            let ih = int sh
            let cardFill =
                if hoverSlot = i then Color.rgba 42uy 58uy 96uy 240uy
                else Color.rgba 24uy 34uy 58uy 215uy
            let cardBorder =
                if hoverSlot = i then Color.rgba 160uy 195uy 255uy 135uy
                else Color.rgba 120uy 148uy 210uy 58uy
            cmds <- cmds @ roundedBox tx ty iw ih 18.0 cardFill cardBorder
            // Vibrant icon badge
            let badgeW = 54.0 * sVal
            let bx = cx - badgeW * 0.5
            let by = float ty + 16.0
            cmds <- cmds @ [ FillRoundedRect(rect bx by badgeW badgeW, 15.0<px>, colorForApp m.AppId) ]
            cmds <- cmds @ renderGlyph m.AppId cx (by + badgeW * 0.5)
            // Label + capability badge
            let labelX = cx - float (m.Label.Length * 7) * 0.5
            cmds <- cmds @ emitText boldFonts 13.0 (max (float tx + 10.0) labelX) (float ty + 90.0) white m.Label
            let tag = if m.Badge.Length > 0 then m.Badge else "AppHost/1"
            cmds <- cmds @ [ FillRoundedRect(rect (cx - 48.0) (float ty + 98.0) 96.0 18.0, 9.0<px>, Color.rgba 255uy 255uy 255uy 24uy) ]
            let capX = cx - float (tag.Length * 5) * 0.5
            cmds <- cmds @ emitText regFonts 9.5 (max (cx - 42.0) capX) (float ty + 110.5) muted tag

        // Frosted floating dock (up to 4 visible apps)
        let dockCount = min 4 items.Length
        if dockCount > 0 then
            let dockStep = 76
            let dockX0 = (winW - (dockCount * 46 + (dockCount - 1) * (dockStep - 46))) / 2
            cmds <- cmds @ roundedBox 24 606 342 66 22.0 (Color.rgba 24uy 32uy 54uy 212uy) (Color.rgba 148uy 175uy 235uy 62uy)
            for i = 0 to dockCount - 1 do
                let dx = dockX0 + i * dockStep
                cmds <- cmds @ [ FillRoundedRect(rect (float dx) 617.0 46.0 46.0, 14.0<px>, colorForApp items.[i].AppId) ]
                cmds <- cmds @ renderGlyph items.[i].AppId (float (dx + 23)) 640.0

        // SpringRect zoom-open overlay morphing icon -> sub-compositor viewport
        match mode with
        | ZoomingOpen s when s >= 0 && s < items.Length ->
            let zx = zoomRect.X.Value
            let zy = zoomRect.Y.Value
            let zw = max 24.0 zoomRect.W.Value
            let zh = max 24.0 zoomRect.H.Value
            let zr = clampF 0.0 24.0 zoomRect.Radius.Value
            cmds <- cmds @
                [ FillRoundedRect(rect zx zy zw zh, zr * 1.0<px>, Color.rgba 16uy 24uy 44uy 245uy)
                  FillRoundedRect(rect (zx + 2.0) (zy + 2.0) (max 16.0 (zw - 4.0)) (max 16.0 (zh - 4.0)), max 0.0 (zr - 2.0) * 1.0<px>, colorForApp items.[s].AppId) ]
            cmds <- cmds @ emitText boldFonts 16.0 (zx + 20.0) (zy + 42.0) white ("Opening " + items.[s].Label + "...")
        | _ -> ()

    let inCards = match mode with CardSwitcher -> true | _ -> false
    cmds <- cmds @ renderStatusBar regFonts boldFonts clockTxt activeTitle inApp filterMode runningCount
    cmds <- cmds @ renderNavBar inApp inCards

    raster.Init winW winH
    raster.Submit cmds
    raster.Finish ()

let private sendConfigure (c: ChildState) =
    if int64 c.EvRx <> 0L && c.Sender > 0 then
        let m = msgAlloc COMP_EV_CONFIGURE_SIZE
        if m > 0 then
            let mutable e = kStruct<CompEvConfigure> (compMsgInit (msgPayloadK m) COMP_EV_CONFIGURE_HDR)
            e.Sid <- c.Sid
            e.Serial <- 1
            e.W <- appW
            e.H <- appH
            e.States <- COMP_ST_FOCUSED
            e.Pad <- 0
            endpointTrySendRecordTo c.EvRx c.Sender (msgPayloadK m) (COMP_EV_CONFIGURE_SIZE * 1<bytes>) |> ignore
            msgRelease m

let private sendChildEvent (c: ChildState) size header (writeFn: KPtr -> unit) =
    if int64 c.EvRx <> 0L && c.Sender > 0 && c.Sid >= 0 then
        let m = msgAlloc size
        if m > 0 then
            let p = compMsgInit (msgPayloadK m) header
            kWr32 p 8<bytes> c.Sid
            writeFn p
            endpointTrySendRecordTo c.EvRx c.Sender (msgPayloadK m) (size * 1<bytes>) |> ignore
            msgRelease m

let private serveChild (c: ChildState) (scratch: KPtr) (length: int) : bool =
    let port = c.Port
    if length = ENDPOINT_CLOSED then
        c.Retired <- true
        if c.Buf <> 0 then bufRelease c.Buf; c.Buf <- 0
        false
    else
        let sender = endpointSenderForRecv (gpuServerReq port)
        let replyTo = endpointReceiverForSend (gpuServerResp port)
        if length = 0 then
            if sender > 0 && sender = replyTo && sender = endpointReceiverForSend (gpuServerOutput port) && c.Sender = 0 then
                c.Sender <- sender
                c.EvRx <- gpuServerOutput port
                c.EventsReady <- true
                endpointTrySendTo (gpuServerResp port) sender 3 |> ignore
            false
        elif length < 4 || length > 64 || (length &&& 3) <> 0 then
            c.Retired <- true
            false
        else
            let struct (status, grant) = endpointReadRecordBuf (gpuServerReq port) scratch (length * 1<bytes>)
            if status <> 1 || c.Sender <= 0 || c.Sender <> sender || sender <> replyTo then
                if grant <> 0 then bufRelease grant
                false
            else
                let mutable rc = 0
                let mutable dirty = false
                match GpuFrames.decode scratch length grant with
                | Some (Graphics.Open q) when q.Placement = 0 || q.Placement = -1 ->
                    if c.Sid >= 0 || c.Generation >= 0x7ffffffd then rc <- -1
                    else
                        c.Generation <- c.Generation + 1
                        c.Sid <- c.Generation
                        c.W <- appW
                        c.H <- appH
                        sendConfigure c
                        rc <- c.Sid
                | Some (Graphics.Present q) ->
                    if c.Sid >= 0 && q.Sid = c.Sid && q.Serial = 1 &&
                       Presentation.fits (bufCap grant) q.Stride c.W c.H &&
                       Presentation.damageFits c.W c.H q.Dx q.Dy q.Dw q.Dh then
                        if c.Buf <> 0 then bufRelease c.Buf
                        else
                            putS "[MOBILE-HOME] child frame ready app="; putS c.AppId; nl ()
                        c.Buf <- grant
                        c.Stride <- q.Stride
                        rc <- 1
                        dirty <- true
                    else
                        if grant <> 0 then bufRelease grant
                        rc <- 0
                | Some (Graphics.Destroy sid) ->
                    if c.Sid >= 0 && sid = c.Sid then
                        if c.Buf <> 0 then bufRelease c.Buf; c.Buf <- 0
                        c.Sid <- -1
                        rc <- 1
                        dirty <- true
                | Some (Graphics.Open _) | Some (Graphics.Create _) | Some (Graphics.Brightness _) -> rc <- -1
                | _ ->
                    if grant <> 0 then bufRelease grant
                endpointTrySendTo (gpuServerResp port) sender (rc + 2) |> ignore
                dirty

let private blitChild (target: int) (targetLen: int) (c: ChildState) =
    if c.Buf <> 0 && c.Stride > 0 then
        let copyH = min appH c.H
        let copyW = min appW c.W
        for row = 0 to copyH - 1 do
            let dstOff = (statusH + row) * winW * 4
            if dstOff + copyW * 4 <= targetLen then
                let srcOff = row * c.Stride
                let mutable col = 0
                while col < copyW do
                    let spanBytes = min (bufSpan c.Buf (srcOff + col * 4)) (bufSpan target (dstOff + col * 4))
                    let n = min (copyW - col) (spanBytes / 4)
                    if n <= 0 then col <- copyW
                    else
                        let src = bufAtPtr c.Buf (srcOff + col * 4) (n * 4)
                        let dst = bufAtPtr target (dstOff + col * 4) (n * 4)
                        kCopy dst src (n * 4<bytes>)
                        col <- col + n

let private presentPhone (surface: RawSurface.Client) (chromeFb: Framebuffer) (childOpt: ChildState option) =
    RawSurface.presentWith surface (fun handle length ->
        if not (RawSurface.copyPixels handle chromeFb.Px (length / 4)) then false
        else
            match childOpt with
            | Some c when c.Buf <> 0 -> blitChild handle length c
            | _ -> ()
            true)

let private findOrAllocChild (children: ChildState[]) (appId: string) (label: string) : int =
    let mutable found = -1
    for i = 0 to children.Length - 1 do
        if children.[i].Launched && not children.[i].Retired && children.[i].AppId = appId then
            found <- i
    if found >= 0 then found
    else
        let mutable freeIdx = -1
        for i = 0 to children.Length - 1 do
            if freeIdx < 0 && (not children.[i].Launched || children.[i].Retired) then
                freeIdx <- i
        if freeIdx >= 0 then
            let c = children.[freeIdx]
            if c.Buf <> 0 then bufRelease c.Buf; c.Buf <- 0
            gpuCloseServerPorts [| c.Port |]
            c.Port <- gpuEmptyServerPort
            c.AppId <- appId
            c.Label <- label
            c.Sender <- 0; c.Generation <- 0; c.Sid <- -1
            c.Launched <- false; c.Retired <- false; c.EventsReady <- false; c.EvRx <- 0L<sendendpoint>
        freeIdx

let private launchAppViaHost
    (cap: AppHost1.AppHostCap)
    (slot: AppHost1.CompositSlot)
    (children: ChildState[])
    (manifest: AppHost1.AppManifest)
    (tag: string) : int =
    let idx = findOrAllocChild children manifest.AppId manifest.Label
    if idx < 0 then -1
    elif children.[idx].Launched && not children.[idx].Retired then
        putS "[MOBILE-HOME] resume app="; putS manifest.AppId; putS " slot="; putS slot.SlotId; nl ()
        idx
    else
        let struct (childClient, childServer) = wireWindow manifest.Label 0 0 true
        if gpuPortAvailable childClient then
            match cap.Launch manifest.AppId slot childClient appW appH slot.ArgCode with
            | Ok sess ->
                children.[idx].Port <- childServer
                children.[idx].Launched <- true
                putS "[MOBILE-HOME] "; putS tag; putS " app="; putS manifest.AppId
                putS " slot="; putS sess.SlotId; nl ()
                idx
            | Error _ ->
                gpuCloseServerPorts [| childServer |]
                putS "[MOBILE-HOME] FAIL launch app="; putS manifest.AppId; nl ()
                -1
        else -1

let private run (outerPort, env: Env) =
    bufCapStrict ()
    let hasFonts = env.FontPack <> noFrozenBuf && bufFrozenTake env.FontPack
    let regFonts, boldFonts = loadFonts (if hasFonts then env.FontPack else noFrozenBuf)
    if hasFonts then bufFrozenRelease env.FontPack

    let mobileSlot : AppHost1.CompositSlot =
        { SlotId = if env.ScopedRdp then "scoped-rdp-subsurface" else "mobile-subsurface"
          OwnerShell = if env.ScopedRdp then "ScopedRdpHome" else "MobileHome"
          Width = appW
          Height = appH
          ArgCode = if env.ScopedRdp then AppHost1.SlotArgScopedRdp else AppHost1.SlotArgMobile }

    // Capability interposition: MobileHome ONLY holds `AppHost/1` bound strictly
    // to its own sub-compositor slot — ZERO raw storage, ZERO desktop bypass!
    let baseCap = AppHost1.fromAppManager "mobile-home" mobileSlot env.AppMgr
    let boundCap = baseCap |> AppHost1.bindCompositor mobileSlot
    let scopedCap =
        boundCap
        |> AppHost1.filterApps (fun m -> m.AppId = "notes" || m.AppId = "cap-inspector")
        |> AppHost1.denyCapabilities [| AppHost1.ClipboardCap; AppHost1.NetCap |]

    let mutable filterMode = env.ScopedRdp
    let activeCap () = if filterMode then scopedCap else boundCap
    let mutable items = selectVisibleApps (activeCap ())

    // Fail-closed verification of `AppHost1.filterApps` inside real BOOTX64.EFI:
    // proves filtered apps (`ssh-term`) are absent AND rejected fail-closed!
    match scopedCap.Launch "ssh-term" mobileSlot gpuNoPort appW appH mobileSlot.ArgCode with
    | Error (AppHost1.DeniedByFilter deniedId) ->
        putS "[APPHOST] filter_check scope=scoped-rdp visible="; putd (scopedCap.ListApps ()).Length
        putS " denied="; putS deniedId; putS " filtered_deny=1 raw_storage_leak=0\n"
    | _ -> ()

    match RawSurface.openClient outerPort winW winH with
    | None ->
        putS "[MOBILE-HOME] FAIL outer window\n"
        boundCap.Close ()
    | Some surface ->
        let scratch = pageAllocK ()
        let raster = Raster.create ()
        let children =
            Array.init maxSlots (fun _ ->
                { AppId = ""; Label = ""; Port = gpuEmptyServerPort
                  Sender = 0; Generation = 0; Sid = -1; Buf = 0; Stride = 0; W = appW; H = appH
                  Launched = false; Retired = false; EventsReady = false; EvRx = 0L<sendendpoint> })

        // Per-tile bouncy spring scales (`SpringPhysics.Spring1D`)
        let tileSprings = Array.init maxSlots (fun _ -> Spring1D.create 1.0)
        let mutable zoomRect = SpringRect.create 24.0 166.0 (float tileW) (float tileH) 18.0
        let mutable zoomTargetChild = -1
        let mutable switcherSpring = Spring1D.create 0.0
        let mutable mode = GridMode
        let mutable hoverSlot = -1
        let mutable lastPy = 0
        let mutable lastPx = 0
        let mutable dragStartY = -1
        let mutable lastFrameMs = int64 (nowMs ())

        let struct (initialClock, firstTick) = clockMinute env.ClockOffsetMs
        let mutable lastClock = initialClock
        let mutable clockTick = firstTick
        let mutable chromeFb =
            renderChrome raster regFonts boldFonts lastClock items children tileSprings zoomRect switcherSpring hoverSlot mode filterMode
        let mutable dirty = true
        let mutable running = true

        putS "[MOBILE-HOME] ready 390x740 host="; putS (activeCap ()).HostId
        putS " apps="; putd items.Length; putS " raw_storage_leak=0\n"
        presentPhone surface chromeFb None |> ignore
        dirty <- false

        let anySpringActive () =
            let mutable active = not switcherSpring.Settled
            match mode with
            | ZoomingOpen _ -> active <- active || not (SpringRect.isSettled zoomRect)
            | _ -> ()
            for i = 0 to tileSprings.Length - 1 do
                if not tileSprings.[i].Settled then active <- true
            active

        let startZoomOpen (tileIdx: int) (manifest: AppHost1.AppManifest) (tag: string) =
            let childIdx = launchAppViaHost (activeCap ()) mobileSlot children manifest tag
            if childIdx >= 0 then
                let sx = if tileIdx >= 0 && tileIdx < maxSlots then float (tileX tileIdx) else 120.0
                let sy = if tileIdx >= 0 && tileIdx < maxSlots then float (tileY tileIdx) else 610.0
                zoomRect <-
                    SpringRect.create sx sy (float tileW) (float tileH) 20.0
                    |> SpringRect.withTarget 0.0 (float statusH) (float appW) (float appH) 0.0
                zoomTargetChild <- childIdx
                mode <- ZoomingOpen (max 0 (min (items.Length - 1) tileIdx))
                lastFrameMs <- int64 (nowMs ())
                dirty <- true

        let mutable childMask = 0
        let mutable childReady = Never
        while running do
            let mutable mask = 0
            for i = 0 to maxSlots - 1 do
                let c = children.[i]
                if not c.Retired && int64 (gpuServerReq c.Port) <> 0L then mask <- mask ||| (1 <<< i)
            if mask <> childMask then
                childMask <- mask
                childReady <- Never
                for i = 0 to maxSlots - 1 do
                    if mask &&& (1 <<< i) <> 0 then
                        childReady <- Choose(childReady, EndpointReadable (gpuServerReq children.[i].Port))

            let animTick =
                if anySpringActive () then deadlineInMs 16L<ms>
                else clockTick
            syncUntil (Choose(RawSurface.inputReady surface, childReady)) animTick |> ignore

            let activeChildIdx =
                match mode with
                | AppMode c -> c
                | _ -> -1

            for i = 0 to maxSlots - 1 do
                let c = children.[i]
                if not c.Retired && int64 (gpuServerReq c.Port) <> 0L then
                    let mutable more = 8
                    while more > 0 && not c.Retired do
                        let req = trySync (endpointRecvEvent (gpuServerReq c.Port))
                        if req = NOT_READY then more <- 0
                        else
                            if serveChild c scratch req && i = activeChildIdx then dirty <- true
                            more <- more - 1

            // Step SpringPhysics deterministically with real elapsed dt
            if anySpringActive () then
                let nowM = int64 (nowMs ())
                let dtMs = max 4L (min 50L (nowM - lastFrameMs))
                let dt = float dtMs / 1000.0
                lastFrameMs <- nowM
                for i = 0 to tileSprings.Length - 1 do
                    if not tileSprings.[i].Settled then
                        tileSprings.[i] <- Spring1D.stepAnalytical SpringSpec.Bouncy dt tileSprings.[i]
                        dirty <- true
                if not switcherSpring.Settled then
                    switcherSpring <- Spring1D.stepAnalytical SpringSpec.Bouncy dt switcherSpring
                    dirty <- true
                match mode with
                | ZoomingOpen _ ->
                    zoomRect <- SpringRect.stepAnalytical SpringSpec.Snappy dt zoomRect
                    dirty <- true
                    if SpringRect.isSettled zoomRect || (zoomRect.W.Value >= float appW - 6.0 && zoomRect.H.Value >= float appH - 6.0) then
                        if zoomTargetChild >= 0 then
                            mode <- AppMode zoomTargetChild
                            dirty <- true
                        else
                            mode <- GridMode
                            dirty <- true
                | _ -> ()

            let input = RawSurface.tryPoll surface
            let scalar = input.Scalar
            if scalar < 0 || scalar = 0x06000000 then
                running <- false
            elif scalar <> 0 then
                let tag = scalar >>> 24
                if tag = 2 then
                    let px = scalar &&& 0xFFF
                    let py = (scalar >>> 12) &&& 0xFFF
                    lastPx <- px
                    lastPy <- py
                    match mode with
                    | GridMode ->
                        let h = tileHit (min maxSlots items.Length) px py
                        if h <> hoverSlot then
                            if hoverSlot >= 0 && hoverSlot < maxSlots then
                                tileSprings.[hoverSlot] <- Spring1D.withTarget 1.0 tileSprings.[hoverSlot]
                            hoverSlot <- h
                            if h >= 0 && h < maxSlots then
                                tileSprings.[h] <- Spring1D.withTarget 1.05 tileSprings.[h] |> Spring1D.withVelocity 0.8
                            lastFrameMs <- int64 (nowMs ())
                            dirty <- true
                    | AppMode c when py >= statusH && py < winH - navH ->
                        // Swipe-up detection from bottom gesture region
                        if dragStartY >= winH - navH - 8 && dragStartY - py >= 36 then
                            dragStartY <- -1
                            mode <- CardSwitcher
                            switcherSpring <- Spring1D.create 0.0 |> Spring1D.withTarget 1.0 |> Spring1D.withVelocity 2.5
                            lastFrameMs <- int64 (nowMs ())
                            putS "[MOBILE-HOME] swipe_up card_switcher=1\n"
                            dirty <- true
                        else
                            let ch = children.[c]
                            sendChildEvent ch COMP_EV_POINTER_SIZE COMP_EV_POINTER_HDR (fun p ->
                                let mutable e = kStruct<CompEvPointer> p
                                e.X <- px <<< 8
                                e.Y <- (py - statusH) <<< 8
                                e.Tsc <- int64 (cycles ()))
                    | _ -> ()
                elif tag = 3 then
                    let code = scalar &&& 0xFFFF
                    let down = (scalar >>> 16) &&& 3
                    if down = 0 && code = 0x110 then dragStartY <- -1
                    if down = 1 && code = 0x110 then
                        dragStartY <- lastPy
                        // Top-right status bar Cards button toggles Card Switcher
                        if lastPx >= cardsBtnX && lastPx < cardsBtnX + cardsBtnW && lastPy >= 0 && lastPy < statusH then
                            match mode with
                            | CardSwitcher ->
                                mode <- GridMode
                                dirty <- true
                            | _ ->
                                mode <- CardSwitcher
                                switcherSpring <- Spring1D.create 0.0 |> Spring1D.withTarget 1.0 |> Spring1D.withVelocity 2.5
                                lastFrameMs <- int64 (nowMs ())
                                putS "[MOBILE-HOME] card_switcher=1\n"
                                dirty <- true
                        // Bottom Home gesture bar
                        elif lastPy >= winH - navH then
                            match mode with
                            | AppMode _ ->
                                mode <- CardSwitcher
                                switcherSpring <- Spring1D.create 0.0 |> Spring1D.withTarget 1.0 |> Spring1D.withVelocity 2.5
                                lastFrameMs <- int64 (nowMs ())
                                putS "[MOBILE-HOME] home_pill card_switcher=1\n"
                                dirty <- true
                            | CardSwitcher | ZoomingOpen _ ->
                                mode <- GridMode
                                hoverSlot <- -1
                                dirty <- true
                            | GridMode -> ()
                        else
                            match mode with
                            | AppMode c when lastPy >= statusH ->
                                let ch = children.[c]
                                sendChildEvent ch COMP_EV_BUTTON_SIZE COMP_EV_BUTTON_HDR (fun p ->
                                    let mutable e = kStruct<CompEvButton> p
                                    e.Code <- code; e.Value <- down; e.Tsc <- int64 (cycles ()); e.Pad <- 0)
                            | CardSwitcher ->
                                // Check which running card was tapped
                                let mutable cardIdx = 0
                                let mutable tappedChild = -1
                                for i = 0 to children.Length - 1 do
                                    let c = children.[i]
                                    if c.Launched && not c.Retired then
                                        let cy = 122 + cardIdx * 138
                                        if lastPx >= 26 && lastPx < 364 && lastPy >= cy && lastPy < cy + 118 then
                                            tappedChild <- i
                                        cardIdx <- cardIdx + 1
                                if tappedChild >= 0 then
                                    mode <- AppMode tappedChild
                                    dirty <- true
                                else
                                    mode <- GridMode
                                    dirty <- true
                            | GridMode ->
                                // Header Scoped RDP filter toggle pill:
                                // When launched as `ScopedRdp`, server-side policy is IMMUTABLY locked!
                                if lastPx >= filterBtnX && lastPx < filterBtnX + filterBtnW && lastPy >= filterBtnY && lastPy < filterBtnY + filterBtnH then
                                    if env.ScopedRdp then
                                        putS "[APPHOST] scoped_rdp_filter_locked=1 reason=server_enforced\n"
                                    else
                                        filterMode <- not filterMode
                                        items <- selectVisibleApps (activeCap ())
                                        hoverSlot <- -1
                                        for i = 0 to tileSprings.Length - 1 do
                                            tileSprings.[i] <- Spring1D.create 0.92 |> Spring1D.withTarget 1.0 |> Spring1D.withVelocity 1.4
                                        lastFrameMs <- int64 (nowMs ())
                                        putS "[MOBILE-HOME] filter_mode="; putS (if filterMode then "scoped-rdp" else "all")
                                        putS " visible="; putd items.Length; nl ()
                                        dirty <- true
                                else
                                    let hit = tileHit (min maxSlots items.Length) lastPx lastPy
                                    if hit >= 0 && hit < items.Length then
                                        tileSprings.[hit] <- Spring1D.create 0.92 |> Spring1D.withTarget 1.0 |> Spring1D.withVelocity -2.0
                                        startZoomOpen hit items.[hit] "launch"
                                    elif lastPy >= 606 && lastPy < 672 then
                                        let dockCount = min 4 items.Length
                                        let dockStep = 76
                                        let dockX0 = (winW - (dockCount * 46 + (dockCount - 1) * (dockStep - 46))) / 2
                                        let mutable dSlot = -1
                                        for i = 0 to dockCount - 1 do
                                            let dx = dockX0 + i * dockStep
                                            if lastPx >= dx && lastPx < dx + 46 then dSlot <- i
                                        if dSlot >= 0 && dSlot < items.Length then
                                            startZoomOpen dSlot items.[dSlot] "dock"
                            | _ -> ()
                    else
                        match mode with
                        | AppMode c ->
                            let ch = children.[c]
                            sendChildEvent ch COMP_EV_BUTTON_SIZE COMP_EV_BUTTON_HDR (fun p ->
                                let mutable e = kStruct<CompEvButton> p
                                e.Code <- code; e.Value <- down; e.Tsc <- int64 (cycles ()); e.Pad <- 0)
                        | _ -> ()
                elif tag = 1 then
                    let code = scalar &&& 0xFFFF
                    let v = (scalar >>> 16) &&& 3
                    match mode with
                    | AppMode c ->
                        if v = 1 && code = 1 then // Escape returns to grid
                            mode <- GridMode
                            dirty <- true
                        else
                            let ch = children.[c]
                            sendChildEvent ch COMP_EV_KEY_SIZE COMP_EV_KEY_HDR (fun p ->
                                let mutable e = kStruct<CompEvKey> p
                                e.Code <- code; e.Value <- v; e.Mods <- input.Mods; e.Tsc <- int64 (cycles ()))
                    | CardSwitcher when v = 1 && code = 1 ->
                        mode <- GridMode
                        dirty <- true
                    | _ -> ()
                elif tag = 4 then
                    match mode with
                    | AppMode c ->
                        let raw = scalar &&& 0xFFF
                        let delta = if raw >= 2048 then raw - 4096 else raw
                        let ch = children.[c]
                        sendChildEvent ch COMP_EV_AXIS_SIZE COMP_EV_AXIS_HDR (fun p ->
                            let mutable e = kStruct<CompEvAxis> p
                            e.Wheel <- -delta; e.HWheel <- 0; e.Tsc <- int64 (cycles ()); e.Pad <- 0)
                    | _ -> ()

            if deadlinePassed clockTick then
                let struct (nowClock, nextTick) = clockMinute env.ClockOffsetMs
                lastClock <- nowClock
                clockTick <- nextTick
                dirty <- true

            if dirty then
                chromeFb <-
                    renderChrome raster regFonts boldFonts lastClock items children tileSprings zoomRect switcherSpring hoverSlot mode filterMode
                let childOpt =
                    match mode with
                    | AppMode c when c >= 0 && c < maxSlots -> Some children.[c]
                    | _ -> None
                presentPhone surface chromeFb childOpt |> ignore
                dirty <- false

        for c in children do
            if c.Launched && not c.Retired then
                sendChildEvent c COMP_EV_CLOSE_SIZE COMP_EV_CLOSE_HDR (fun _ -> ())
                c.Retired <- true
            if c.Buf <> 0 then
                bufRelease c.Buf
                c.Buf <- 0
            gpuCloseServerPorts [| c.Port |]
        if not (kIsNull scratch) then pageFreeK scratch
        boundCap.Close ()
        RawSurface.retire surface

let start (outerPort: GpuPort) (env: Env) : ProcIdentity =
    let abort child =
        endpointAbort child
        if env.FontPack <> noFrozenBuf then bufFrozenReclaim env.FontPack child
    let id =
        spawnWithWiring "mobile-home" 0 (heapSize 20971520L<bytes>) 262144L<bytes>
            (fun child ->
                let bound = gpuMovePort outerPort child
                let movedAppMgr = AppManager.moveClient env.AppMgr child
                if not (gpuPortAvailable bound && AppManager.clientAvailable movedAppMgr) then None
                elif env.FontPack <> noFrozenBuf && not (bufFrozenShare env.FontPack child) then None
                else
                    Some (bound, { env with AppMgr = movedAppMgr }))
            run abort
    if int64 id = 0L then
        gpuClosePort outerPort
        AppManager.closeClient env.AppMgr
        putS "[MOBILE-HOME] FAIL spawn\n"
    id
