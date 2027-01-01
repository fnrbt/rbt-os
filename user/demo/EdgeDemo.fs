module EdgeDemo

// ============================================================================
// Pure-F# In-Guest Microsoft Edge 159 Live Desktop Choreography + Prism Top Bar
//
// Activated via fw_cfg:
//   - opt/fsc/edge-demo=1  : Prism OsPanel top bar + live HID choreography
//   - opt/fsc/edge-panel=1 : Prism OsPanel top bar only (for interactive probes)
// ============================================================================

[<Literal>]
let private DEMO_W = 1280
[<Literal>]
let private DEMO_H = 800

type EdgeDemoPlan =
    { RunScript: bool
      InputTx: SendEndpoint
      InputRx: RecvEndpoint }

let private sleepMs (ms: int) : unit =
    if ms > 0 then syncUntil Never (deadlineInMs (int64 ms * 1L<ms>)) |> ignore

let private moveAbs (tx: SendEndpoint) (x: int) (y: int) : unit =
    let ax = max 0 (min 32767 ((x * 32767) / (DEMO_W - 1)))
    let ay = max 0 (min 32767 ((y * 32767) / (DEMO_H - 1)))
    inputSend tx INPUT_ABS 0 ABS_X ax
    inputSend tx INPUT_ABS 0 ABS_Y ay
    inputSend tx INPUT_SYN 0 0 0

let private setBtn (tx: SendEndpoint) (pressed: bool) : unit =
    inputSend tx INPUT_BTN 0 0 (if pressed then 1 else 0)
    inputSend tx INPUT_SYN 0 0 0

let private scrollWheel (tx: SendEndpoint) (delta: int) : unit =
    inputSend tx INPUT_REL 0 8 delta
    inputSend tx INPUT_SYN 0 0 0

let private sendHidKey (tx: SendEndpoint) (usage: int) (shift: bool) : unit =
    if shift then
        inputSend tx INPUT_KEY 0 0xE1 1
        inputSend tx INPUT_SYN 0 0 0
        sleepMs 12
    inputSend tx INPUT_KEY 0 usage 1
    inputSend tx INPUT_SYN 0 0 0
    sleepMs 28
    inputSend tx INPUT_KEY 0 usage 0
    inputSend tx INPUT_SYN 0 0 0
    if shift then
        sleepMs 12
        inputSend tx INPUT_KEY 0 0xE1 0
        inputSend tx INPUT_SYN 0 0 0
    sleepMs 28

let private sendCtrlKey (tx: SendEndpoint) (usage: int) : unit =
    inputSend tx INPUT_KEY 0 0xE0 1 // Left Ctrl
    inputSend tx INPUT_SYN 0 0 0
    sleepMs 16
    inputSend tx INPUT_KEY 0 usage 1
    inputSend tx INPUT_SYN 0 0 0
    sleepMs 30
    inputSend tx INPUT_KEY 0 usage 0
    inputSend tx INPUT_SYN 0 0 0
    sleepMs 16
    inputSend tx INPUT_KEY 0 0xE0 0
    inputSend tx INPUT_SYN 0 0 0
    sleepMs 30

let private hidOfChar (c: char) : struct (int * bool) =
    if c >= 'a' && c <= 'z' then struct (4 + (int c - int 'a'), false)
    elif c >= 'A' && c <= 'Z' then struct (4 + (int c - int 'A'), true)
    elif c >= '1' && c <= '9' then struct (30 + (int c - int '1'), false)
    elif c = '0' then struct (39, false)
    elif c = '\n' then struct (40, false)
    elif c = ' ' then struct (44, false)
    elif c = '-' then struct (45, false)
    elif c = '_' then struct (45, true)
    elif c = '.' then struct (55, false)
    elif c = '/' then struct (56, false)
    elif c = ':' then struct (51, true)
    else struct (0, false)

let private typeAscii (tx: SendEndpoint) (s: string) : unit =
    for i = 0 to s.Length - 1 do
        let struct (u, sh) = hidOfChar s.[i]
        if u > 0 then sendHidKey tx u sh

let private scriptProc (inputTx: SendEndpoint) =
    bufCapStrict ()
    let mutable curX = 640
    let mutable curY = 400

    let smoothMove (x1: int) (y1: int) (steps: int) (stepMs: int) =
        let x0 = curX
        let y0 = curY
        for i = 1 to steps do
            let x = x0 + ((x1 - x0) * i) / steps
            let y = y0 + ((y1 - y0) * i) / steps
            moveAbs inputTx x y
            sleepMs stepMs
        curX <- x1; curY <- y1

    let dragFromTo (x0: int) (y0: int) (x1: int) (y1: int) (steps: int) (stepMs: int) (pauseMs: int) =
        smoothMove x0 y0 10 16
        sleepMs 45
        setBtn inputTx true
        sleepMs 40
        for i = 1 to steps do
            let x = x0 + ((x1 - x0) * i) / steps
            let y = y0 + ((y1 - y0) * i) / steps
            moveAbs inputTx x y
            sleepMs stepMs
        setBtn inputTx false
        curX <- x1; curY <- y1
        sleepMs pauseMs

    let waitFor (cond: unit -> bool) (timeoutMs: int) : bool =
        let dl = deadlineInMs (int64 timeoutMs * 1L<ms>)
        while not (cond ()) && not (deadlinePassed dl) do
            sleepMs 50
        cond ()

    putS "[EDGE-DEMO] waiting for GPU ready...\n"
    waitFor (fun () -> gpuReady <> 0) 30000 |> ignore

    putS "[EDGE-DEMO] waiting for live Microsoft Edge 159 window...\n"
    let found = waitFor (fun () -> winDemoFramedCount > 0 && winDemoFocusW > 400) 90000
    putS "[EDGE-DEMO] window found="; putd (if found then 1 else 0)
    putS " rect="; putd winDemoFocusX; putS ","; putd winDemoFocusY
    putS " "; putd winDemoFocusW; putS "x"; putd winDemoFocusH; nl ()

    if found then
        sleepMs 45000
        let wx = winDemoFocusX
        let ww = winDemoFocusW
        let wh = winDemoFocusH
        let wy = min winDemoFocusY (DEMO_H - wh - 2)
        moveAbs inputTx (wx + ww / 2) (wy + wh / 2)
        curX <- wx + ww / 2; curY <- wy + wh / 2
        sleepMs 300

        putS "[DINAH-V4] REC_STATE=RECORD\n"
        // Act 1: Hero hold on initial site
        sleepMs 3000

        // Act 2: Silky hardware-composited scrolling down & up
        for _ = 1 to 6 do
            scrollWheel inputTx (-2)
            sleepMs 280
        sleepMs 1500
        for _ = 1 to 6 do
            scrollWheel inputTx 2
            sleepMs 240
        sleepMs 1200

        // Act 3: Spine titlebar drag across prism.rbta wallpaper
        let spineX = max 12 (wx - 20)
        let spineY = wy + 120
        let dstX = max 28 (spineX - 96)
        let dstY = max 92 (spineY - 20)
        dragFromTo spineX spineY dstX dstY 26 20 800
        dragFromTo dstX dstY spineX spineY 24 20 1500

        putS "[DINAH-V4] REC_STATE=STOP\n"
        sleepMs 700

    putS "[EDGE-DEMO] complete; powering off via ACPI S5\n"
    acpiPoweroff ()

let makeEdgePanelOverlay (struct (w: int, h: int, uiFonts: DesktopHost.UiFonts option, themeName: string)) : HostedOverlay option =
    Composit.Shell.PrismSurface.setArtProvider DesktopArt.wallpaper
    gpuApplyTheme themeName |> ignore
    let appsW =
        match uiFonts with
        | Some f -> int (ceil (Rbt.Renderer.Text.measureWidthWithFallback [ f.Bold; f.Regular ] 13.0 "Apps"))
        | None -> -1
    let chosenFonts =
        if appsW > 0 then uiFonts else None
    putS "[EDGE-DEMO] OsPanel w="; putd w; putS " h="; putd h
    putS " appsW="; putd appsW
    putS " art0="; putd (if DesktopArt.has 0 then 1 else 0)
    putS " fallback="; putd (if chosenFonts.IsNone then 1 else 0); nl ()
    let menuItems =
        [| ("Microsoft Edge", "NT")
           ("Terminal", "OS")
           ("Files", "OS")
           ("Browser", "OS") |]
    let clockOffsetMs = 1767176640000L
    let panel = OsPanel.create w h clockOffsetMs chosenFonts 0 menuItems
    let panelAction (action: OsPanel.Action) : HostedOverlayAction =
        match action with
        | OsPanel.FocusWindow sid -> OverlayFocusWindow sid
        | OsPanel.SelectSource id -> OverlaySelectSource id
        | OsPanel.SwitchWorkspace ws -> OverlaySwitchWorkspace ws
        | _ -> OverlayNone
    putS "[EDGE-DEMO] Prism top bar (OsPanel) enabled on scanout\n"
    Some
        { TopInset = fun () -> OsPanel.reservedTop panel
          PopupBounds = fun () -> OsPanel.popupBounds panel
          Blit = fun fb stride cx0 cy0 cx1 cy1 -> OsPanel.blit panel fb stride cx0 cy0 cx1 cy1
          Captures = fun x y -> OsPanel.captures panel x y
          Move = fun x y -> OsPanel.move panel x y
          Button = fun x y isDown -> panelAction (OsPanel.button panel x y isDown)
          Key = fun code pressed ->
              match OsPanel.key panel code pressed with
              | Some action -> Some (panelAction action)
              | None -> None
          ToggleLauncher = fun () -> OsPanel.toggleLauncher panel
          ToggleAppearance = fun () -> OsPanel.toggleAppearance panel
          SetWorkspace = fun ws -> OsPanel.setWorkspace panel ws
          SetReducedMotion = fun reduced -> OsPanel.setReducedMotion panel reduced
          Dismiss = fun () -> OsPanel.dismiss panel
          Resize = fun nw nh -> OsPanel.setSize panel nw nh
          UpdateWindows = fun rawTabs ->
              let tabs = Array.init rawTabs.Length (fun i -> let (sid, title, focused) = rawTabs.[i] in ({ Sid = sid; Title = title; Focused = focused }: OsPanel.WindowTab))
              OsPanel.updateWindows panel tabs
          Tick = fun recording source ->
              OsPanel.setSource panel source
              OsPanel.setRecording panel recording
              OsPanel.tick panel || panel.Dirty
          IsAnimating = fun () -> OsPanel.isAnimating panel
          OnBoot = fun () -> [||]
          MachineRenders = None
          Wakes = [||] }

let prepare () : EdgeDemoPlan option =
    let runScript = fwcfgFind "opt/fsc/edge-demo" <> 0
    let panelOnly = fwcfgFind "opt/fsc/edge-panel" <> 0
    if not runScript && not panelOnly then None
    else
        let struct (inTx, inRx) = inputOpen ()
        Some { RunScript = runScript; InputTx = inTx; InputRx = inRx }

let boot (plan: EdgeDemoPlan option) : unit =
    match plan with
    | Some p when p.RunScript ->
        let scrCpu = if rtOnlineCpus > 2 then 2 elif rtOnlineCpus > 1 then 1 else 0
        let id =
            spawnWithEndpointWiring "edge-demo-script" scrCpu (heapSize 4194304L<bytes>) 65536L<bytes>
                (fun id -> Some (inputMoveSend p.InputTx id))
                scriptProc
        if int64 id = 0L then kernelPanic "edge-demo-script spawn"
    | _ -> ()
