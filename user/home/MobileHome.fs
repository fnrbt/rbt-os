module MobileHome

// Modern portrait Mobile Home environment running recursively inside a window
// handed to it by Desktop Home. Styled in sharp contrast to classic wm2:
// midnight-indigo glassmorphism, rounded vibrant icon tiles with vector glyphs,
// Dynamic-Island status pill, live vmnet indicator, and a bottom Home gesture pill.
//
// Hosts the EXACT SAME stateless apps (Browser, Containers, Dinah REPL, SSH Term)
// full-bleed inside its own frameless recursive surface server (390 x 674)
// between the 32px status bar and 34px Home gesture bar.

open Rbt.Renderer
open Rbt.Renderer.Types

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

// Child app slot indices handed out by Mobile Home
[<Literal>]
let slotBrowser = 0
[<Literal>]
let slotContainers = 1
[<Literal>]
let slotDinahRepl = 2
[<Literal>]
let slotSshTerm = 3
[<Literal>]
let slotMobile = 4
[<Literal>]
let gridCount = 4
[<Literal>]
let slotCount = 5

type private ChildState =
    { mutable Port: GpuServerPort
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
      AppMgr: AppManager.Client }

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

// Modern 2x2 grid tile geometry (hit-tested identically to painting)
let private tileX i = if i % 2 = 0 then 28 else 206
let private tileY i = if i < 2 then 212 else 388
[<Literal>]
let private tileW = 156
[<Literal>]
let private tileH = 152

let private dockHit x y =
    // Bottom gesture pill or dock icon quick switch
    if y >= winH - navH then 99
    else -1

let private tileHit x y =
    let mutable hit = -1
    for i = 0 to gridCount - 1 do
        let tx = tileX i
        let ty = tileY i
        if x >= tx && x < tx + tileW && y >= ty && y < ty + tileH then hit <- i
    hit

let private renderGlyph slot cx cy =
    let white = Color.rgb 255uy 255uy 255uy
    let soft = Color.rgba 255uy 255uy 255uy 190uy
    match slot with
    | 0 -> // Browser: minimalist globe
        [ FillCircle(vec2 cx cy, 18.0<px>, Color.rgba 255uy 255uy 255uy 55uy)
          FillCircle(vec2 cx cy, 14.0<px>, white)
          FillCircle(vec2 cx cy, 11.5<px>, Color.rgb 37uy 99uy 235uy)
          Line(vec2 (cx - 12.0) cy, vec2 (cx + 12.0) cy, white, 1.8<px>)
          Line(vec2 cx (cy - 12.0), vec2 cx (cy + 12.0), white, 1.8<px>)
          FillRoundedRect(rect (cx - 6.0) (cy - 11.5) 12.0 23.0, 6.0<px>, Color.rgba 255uy 255uy 255uy 70uy) ]
    | 1 -> // Containers: stacked isometric layers
        [ FillRoundedRect(rect (cx - 15.0) (cy - 13.0) 30.0 8.0, 3.0<px>, white)
          FillRoundedRect(rect (cx - 15.0) (cy - 3.0) 30.0 8.0, 3.0<px>, soft)
          FillRoundedRect(rect (cx - 15.0) (cy + 7.0) 30.0 8.0, 3.0<px>, Color.rgba 255uy 255uy 255uy 135uy) ]
    | 2 -> // Dinah REPL: crisp >_
        [ Line(vec2 (cx - 13.0) (cy - 9.0), vec2 (cx - 3.0) cy, white, 3.0<px>)
          Line(vec2 (cx - 3.0) cy, vec2 (cx - 13.0) (cy + 9.0), white, 3.0<px>)
          Line(vec2 (cx + 1.0) (cy + 8.0), vec2 (cx + 14.0) (cy + 8.0), soft, 3.0<px>) ]
    | 3 -> // SSH Term: rounded terminal frame
        [ FillRoundedRect(rect (cx - 16.0) (cy - 12.0) 32.0 24.0, 5.0<px>, Color.rgba 255uy 255uy 255uy 45uy)
          Line(vec2 (cx - 10.0) (cy - 4.0), vec2 (cx - 4.0) cy, white, 2.2<px>)
          Line(vec2 (cx - 4.0) cy, vec2 (cx - 10.0) (cy + 4.0), white, 2.2<px>)
          Line(vec2 (cx - 1.0) (cy + 4.0), vec2 (cx + 9.0) (cy + 4.0), white, 2.2<px>) ]
    | _ -> // Nested Mobile Home: rounded squares inside each other
        [ FillRoundedRect(rect (cx - 15.0) (cy - 12.0) 30.0 24.0, 5.0<px>, Color.rgba 255uy 255uy 255uy 55uy)
          FillRoundedRect(rect (cx - 8.0) (cy - 6.0) 16.0 12.0, 3.0<px>, white) ]

let private renderStatusBar (regFonts: Text.FontData list) (boldFonts: Text.FontData list) clockTxt activeTitle (inApp: bool) =
    let barBg = if inApp then Color.rgb 13uy 18uy 32uy else Color.rgba 12uy 17uy 32uy 220uy
    let white = Color.rgb 244uy 247uy 255uy
    let muted = Color.rgb 152uy 166uy 196uy
    let green = Color.rgb 52uy 211uy 153uy
    let mutCmds =
        [ FillRect(rect 0.0 0.0 (float winW) (float statusH), barBg) ]
        @ emitText boldFonts 12.0 16.0 20.0 white clockTxt
        // Dynamic-Island center pill
        @ [ FillRoundedRect(rect 141.0 6.0 108.0 20.0, 10.0<px>, Color.rgb 6uy 9uy 18uy)
            FillCircle(vec2 155.0 16.0, 3.2<px>, green) ]
        @ emitText boldFonts 10.5 164.0 19.5 white (if inApp then activeTitle else "rbt-os")
        // Right vmnet indicator + battery pill
        @ emitText regFonts 10.5 304.0 20.0 muted "vmnet"
        @ [ FillRoundedRect(rect 344.0 10.0 24.0 12.0, 3.5<px>, Color.rgba 255uy 255uy 255uy 80uy)
            FillRoundedRect(rect 346.0 12.0 17.0 8.0, 2.0<px>, green)
            FillRoundedRect(rect 369.0 13.0 2.5 6.0, 1.0<px>, Color.rgba 255uy 255uy 255uy 120uy) ]
    mutCmds

let private renderNavBar (inApp: bool) =
    let barBg = if inApp then Color.rgb 13uy 18uy 32uy else Color.rgba 12uy 17uy 32uy 220uy
    let pillCol = if inApp then Color.rgb 240uy 244uy 255uy else Color.rgba 255uy 255uy 255uy 165uy
    [ FillRect(rect 0.0 (float (winH - navH)) (float winW) (float navH), barBg)
      FillRoundedRect(rect (float ((winW - 122) / 2)) (float (winH - 17)) 122.0 5.0, 2.5<px>, pillCol) ]

let private renderChrome (raster: Backend) (regFonts: Text.FontData list) (boldFonts: Text.FontData list) (clockTxt: string) (items: AppManager.ProfileInfo[]) (hoverSlot: int) (activeSlot: int) =
    let white = Color.rgb 246uy 248uy 255uy
    let muted = Color.rgb 156uy 170uy 204uy
    let green = Color.rgb 52uy 211uy 153uy
    let names = Array.init slotCount (fun i -> if i < items.Length then items.[i].Label else "")
    let activeTitle = if activeSlot >= 0 && activeSlot < slotCount then names.[activeSlot] else "rbt-os"
    let inApp = activeSlot >= 0

    let mutable cmds = []
    if inApp then
        cmds <- [ Clear (Color.rgb 13uy 18uy 32uy) ]
    else
        // Rich midnight-indigo backdrop with soft ambient glows (zero tk8.6 look!)
        cmds <-
            [ Clear (Color.rgb 12uy 17uy 32uy)
              FillCircle(vec2 60.0 130.0, 180.0<px>, Color.rgba 37uy 99uy 235uy 46uy)
              FillCircle(vec2 340.0 460.0, 210.0<px>, Color.rgba 124uy 58uy 237uy 42uy)
              FillCircle(vec2 120.0 640.0, 150.0<px>, Color.rgba 5uy 150uy 105uy 30uy) ]

        // Hero greeting
        cmds <- cmds @ emitText boldFonts 22.0 28.0 78.0 white "rbt-os Mobile"
        cmds <- cmds @ emitText regFonts 12.0 28.0 98.0 muted "Pass-through AppManager/1 shell"

        // Modern translucent status card
        cmds <- cmds @ roundedBox 24 114 342 74 16.0 (Color.rgba 26uy 36uy 60uy 215uy) (Color.rgba 120uy 150uy 210uy 60uy)
        cmds <- cmds @ [ FillCircle(vec2 44.0 138.0, 4.5<px>, green) ]
        cmds <- cmds @ emitText boldFonts 13.0 56.0 142.0 white "Linux VM · Podman + crun"
        cmds <- cmds @ emitText regFonts 11.5 40.0 163.0 muted "postgres 10.0.100.10:5432 · aspnet 10.0.100.20:8080"
        cmds <- cmds @ [ FillRoundedRect(rect 294.0 128.0 56.0 20.0, 10.0<px>, Color.rgba 52uy 211uy 153uy 38uy) ]
        cmds <- cmds @ emitText boldFonts 10.0 307.0 141.5 green "LIVE"

        // 2x2 modern vibrant glass app tiles
        let caps = Array.init slotCount (fun i -> if i < items.Length then items.[i].Badge else "")
        let tileColors =
            [| Color.rgb 37uy 99uy 235uy    // Browser blue
               Color.rgb 5uy 150uy 105uy    // Containers emerald
               Color.rgb 124uy 58uy 237uy   // Dinah violet
               Color.rgb 2uy 132uy 199uy    // SSH sky
               Color.rgb 225uy 29uy 72uy |] // Nested Home rose
        let tileCount = min gridCount items.Length
        for i = 0 to tileCount - 1 do
            let tx = tileX i
            let ty = tileY i
            let cardFill =
                if hoverSlot = i then Color.rgba 40uy 54uy 88uy 235uy
                else Color.rgba 24uy 34uy 58uy 210uy
            let cardBorder =
                if hoverSlot = i then Color.rgba 160uy 190uy 255uy 115uy
                else Color.rgba 120uy 148uy 210uy 55uy
            cmds <- cmds @ roundedBox tx ty tileW tileH 20.0 cardFill cardBorder
            // Vibrant icon badge
            cmds <- cmds @ [ FillRoundedRect(rect (float (tx + 46)) (float (ty + 22)) 64.0 64.0, 18.0<px>, tileColors.[i]) ]
            cmds <- cmds @ renderGlyph i (float (tx + 78)) (float (ty + 54))
            // App label + capability chip
            let labelX = float (tx + max 16 ((tileW - names.[i].Length * 7) / 2))
            cmds <- cmds @ emitText boldFonts 13.5 labelX (float (ty + 110)) white names.[i]
            cmds <- cmds @ [ FillRoundedRect(rect (float (tx + 28)) (float (ty + 120)) 100.0 19.0, 9.5<px>, Color.rgba 255uy 255uy 255uy 22uy) ]
            let capX = float (tx + 28 + max 8 ((100 - caps.[i].Length * 6) / 2))
            cmds <- cmds @ emitText regFonts 10.0 capX (float (ty + 133)) muted caps.[i]

        // Frosted floating dock (pass-through: shows up to 5 slots including nested Home)
        let dockCount = min slotCount items.Length
        let dockX0 = if dockCount <= 4 then 48 else 40
        let dockStep = if dockCount <= 4 then 78 else 66
        cmds <- cmds @ roundedBox 24 614 342 66 22.0 (Color.rgba 24uy 32uy 54uy 205uy) (Color.rgba 148uy 175uy 235uy 58uy)
        for i = 0 to dockCount - 1 do
            let dx = dockX0 + i * dockStep
            cmds <- cmds @ [ FillRoundedRect(rect (float dx) 625.0 44.0 44.0, 13.0<px>, tileColors.[i]) ]
            cmds <- cmds @ renderGlyph i (float (dx + 22)) 647.0

    cmds <- cmds @ renderStatusBar regFonts boldFonts clockTxt activeTitle inApp
    cmds <- cmds @ renderNavBar inApp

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
                            putS "[MOBILE-HOME] child frame ready\n"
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

let private launchSlot (appMgr: AppManager.Client) (items: AppManager.ProfileInfo[]) (children: ChildState[]) (slot: int) (tag: string) =
    if slot >= 0 && slot < items.Length && not children.[slot].Launched && AppManager.clientAvailable appMgr then
        let info = items.[slot]
        let struct (childClient, childServer) = wireWindow info.Label 0 0 true
        if gpuPortAvailable childClient then
            if AppManager.launch appMgr info.Id childClient appW appH then
                children.[slot].Port <- childServer
                children.[slot].Launched <- true
                putS "[MOBILE-HOME] "; putS tag; putS " slot="; putd slot; nl ()
            else
                gpuCloseServerPorts [| childServer |]
                putS "[MOBILE-HOME] FAIL launch slot="; putd slot; nl ()

let private run (outerPort, env: Env) =
    bufCapStrict ()
    let hasFonts = env.FontPack <> noFrozenBuf && bufFrozenTake env.FontPack
    let regFonts, boldFonts = loadFonts (if hasFonts then env.FontPack else noFrozenBuf)
    if hasFonts then bufFrozenRelease env.FontPack
    let items = AppManager.list env.AppMgr
    match RawSurface.openClient outerPort winW winH with
    | None ->
        putS "[MOBILE-HOME] FAIL outer window\n"
        AppManager.closeClient env.AppMgr
    | Some surface ->
        let scratch = pageAllocK ()
        let raster = Raster.create ()
        let children =
            Array.init slotCount (fun _ ->
                { Port = gpuEmptyServerPort
                  Sender = 0; Generation = 0; Sid = -1; Buf = 0; Stride = 0; W = appW; H = appH
                  Launched = false; Retired = false; EventsReady = false; EvRx = 0L<sendendpoint> })
        let mutable activeSlot = -1
        let mutable hoverSlot = -1
        let mutable lastPy = 0
        let mutable lastPx = 0
        let struct (initialClock, firstTick) = clockMinute env.ClockOffsetMs
        let mutable lastClock = initialClock
        let mutable tick = firstTick
        let mutable chromeFb = renderChrome raster regFonts boldFonts lastClock items hoverSlot activeSlot
        let mutable dirty = true
        let mutable running = true
        putS "[MOBILE-HOME] ready 390x740 (modern recursive shell)\n"
        presentPhone surface chromeFb None |> ignore
        dirty <- false

        let mutable childMask = 0
        let mutable childReady = Never
        while running do
            // Keep records on each endpoint until serveChild can decode them.
            let mutable mask = 0
            for i = 0 to slotCount - 1 do
                let c = children.[i]
                if not c.Retired && int64 (gpuServerReq c.Port) <> 0L then mask <- mask ||| (1 <<< i)
            if mask <> childMask then
                childMask <- mask
                childReady <- Never
                for i = 0 to slotCount - 1 do
                    if mask &&& (1 <<< i) <> 0 then
                        childReady <- Choose(childReady, EndpointReadable (gpuServerReq children.[i].Port))
            syncUntil (Choose(RawSurface.inputReady surface, childReady)) tick |> ignore
            for i = 0 to slotCount - 1 do
                let c = children.[i]
                if not c.Retired && int64 (gpuServerReq c.Port) <> 0L then
                    let mutable more = 8
                    while more > 0 && not c.Retired do
                        let req = trySync (endpointRecvEvent (gpuServerReq c.Port))
                        if req = NOT_READY then more <- 0
                        else
                            if serveChild c scratch req && i = activeSlot then dirty <- true
                            more <- more - 1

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
                    if activeSlot < 0 then
                        let h = tileHit px py
                        if h <> hoverSlot then
                            hoverSlot <- h
                            chromeFb <- renderChrome raster regFonts boldFonts lastClock items hoverSlot activeSlot
                            dirty <- true
                    elif py >= statusH && py < winH - navH then
                        let c = children.[activeSlot]
                        sendChildEvent c COMP_EV_POINTER_SIZE COMP_EV_POINTER_HDR (fun p ->
                            let mutable e = kStruct<CompEvPointer> p
                            e.X <- px <<< 8
                            e.Y <- (py - statusH) <<< 8
                            e.Tsc <- int64 (cycles ()))
                elif tag = 3 then
                    let code = scalar &&& 0xFFFF
                    let down = (scalar >>> 16) &&& 3
                    if down = 1 && code = 0x110 then
                        if activeSlot >= 0 && lastPy >= winH - navH then
                            // Modern bottom Home gesture pill returns to icon grid
                            activeSlot <- -1
                            hoverSlot <- -1
                            chromeFb <- renderChrome raster regFonts boldFonts lastClock items hoverSlot activeSlot
                            dirty <- true
                        elif activeSlot >= 0 && lastPy >= statusH then
                            let c = children.[activeSlot]
                            sendChildEvent c COMP_EV_BUTTON_SIZE COMP_EV_BUTTON_HDR (fun p ->
                                let mutable e = kStruct<CompEvButton> p
                                e.Code <- code
                                e.Value <- down
                                e.Tsc <- int64 (cycles ())
                                e.Pad <- 0)
                        elif activeSlot < 0 && hoverSlot >= 0 && hoverSlot < items.Length then
                            let slot = hoverSlot
                            activeSlot <- slot
                            launchSlot env.AppMgr items children slot "launch"
                            chromeFb <- renderChrome raster regFonts boldFonts lastClock items hoverSlot activeSlot
                            dirty <- true
                        elif activeSlot < 0 && lastPy >= 614 && lastPy < 680 then
                            let dockCount = min slotCount items.Length
                            let dockX0 = if dockCount <= 4 then 48 else 40
                            let dockStep = if dockCount <= 4 then 78 else 66
                            let mutable dSlot = -1
                            for i = 0 to dockCount - 1 do
                                let dx = dockX0 + i * dockStep
                                if lastPx >= dx && lastPx < dx + 44 then dSlot <- i
                            if dSlot >= 0 then
                                activeSlot <- dSlot
                                launchSlot env.AppMgr items children dSlot "dock launch"
                                chromeFb <- renderChrome raster regFonts boldFonts lastClock items hoverSlot activeSlot
                                dirty <- true
                    elif activeSlot >= 0 then
                        let c = children.[activeSlot]
                        sendChildEvent c COMP_EV_BUTTON_SIZE COMP_EV_BUTTON_HDR (fun p ->
                            let mutable e = kStruct<CompEvButton> p
                            e.Code <- code
                            e.Value <- down
                            e.Tsc <- int64 (cycles ())
                            e.Pad <- 0)
                elif tag = 1 && activeSlot >= 0 then
                    let code = scalar &&& 0xFFFF
                    let v = (scalar >>> 16) &&& 3
                    // Escape / Super returns to Mobile Home grid
                    if v = 1 && code = 1 then
                        activeSlot <- -1
                        chromeFb <- renderChrome raster regFonts boldFonts lastClock items hoverSlot activeSlot
                        dirty <- true
                    else
                        let c = children.[activeSlot]
                        sendChildEvent c COMP_EV_KEY_SIZE COMP_EV_KEY_HDR (fun p ->
                            let mutable e = kStruct<CompEvKey> p
                            e.Code <- code
                            e.Value <- v
                            e.Mods <- input.Mods
                            e.Tsc <- int64 (cycles ()))
                elif tag = 4 && activeSlot >= 0 then
                    let raw = scalar &&& 0xFFF
                    let delta = if raw >= 2048 then raw - 4096 else raw
                    let c = children.[activeSlot]
                    sendChildEvent c COMP_EV_AXIS_SIZE COMP_EV_AXIS_HDR (fun p ->
                        let mutable e = kStruct<CompEvAxis> p
                        e.Wheel <- -delta
                        e.HWheel <- 0
                        e.Tsc <- int64 (cycles ())
                        e.Pad <- 0)

            if deadlinePassed tick then
                let struct (nowClock, nextTick) = clockMinute env.ClockOffsetMs
                lastClock <- nowClock
                tick <- nextTick
                chromeFb <- renderChrome raster regFonts boldFonts lastClock items hoverSlot activeSlot
                dirty <- true

            if dirty then
                let childOpt = if activeSlot >= 0 then Some children.[activeSlot] else None
                presentPhone surface chromeFb childOpt |> ignore
                dirty <- false

        for c in children do
            if c.Buf <> 0 then bufRelease c.Buf
            gpuCloseServerPorts [| c.Port |]
        if not (kIsNull scratch) then pageFreeK scratch
        AppManager.closeClient env.AppMgr
        RawSurface.retire surface

let start (outerPort: GpuPort) (env: Env) : ProcIdentity =
    let abort child =
        endpointAbort child
        if env.FontPack <> noFrozenBuf then bufFrozenReclaim env.FontPack child
    let id =
        spawnWithWiring "mobile-home" 0 (heapSize 16777216L<bytes>) 262144L<bytes>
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
