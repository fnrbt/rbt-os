module DualGpuDemo

let private loadDualUiFonts (fontPack: FrozenBuf) : DesktopHost.UiFonts option =
    if fontPack = noFrozenBuf || not (bufFrozenTake fontPack) then None
    else
        let result =
            match Fonts.openCatalog fontPack with
            | None -> None
            | Some cat ->
                let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
                let lucView = Fonts.grant cat (Fonts.filterByFamilies ["Lucida"])
                let loadPcfQuery family weight italic =
                    match Fonts.matchQuery lucView family weight italic with
                    | Some info ->
                        match Fonts.readFace lucView info.Handle with
                        | Some bytes when Rbt.Renderer.Pcf.isPcfData bytes -> Some (Rbt.Renderer.Text.loadPcf bytes)
                        | _ -> None
                    | None -> None
                let lucBold = loadPcfQuery "Lucida" 700 false
                let lucReg = loadPcfQuery "Lucida" 400 false
                match Fonts.defaultFace view with
                | None -> None
                | Some regInfo ->
                    match Fonts.readFace view regInfo.Handle with
                    | None -> None
                    | Some regBytes ->
                        let reg = WebFont.create ()
                        let hReg = WebFont.register reg regBytes
                        if hReg < 3 then None
                        else
                            match WebFont.scalableFace reg hReg with
                            | None -> None
                            | Some regFace ->
                                let boldFace =
                                    match Fonts.matchQuery view regInfo.Family 700 false with
                                    | Some bi ->
                                        match Fonts.readFace view bi.Handle with
                                        | Some bb ->
                                            let hB = WebFont.register reg bb
                                            if hB >= 3 then WebFont.scalableFace reg hB |> Option.defaultValue regFace else regFace
                                        | None -> regFace
                                    | None -> regFace
                                Some { DesktopHost.Regular = regFace; DesktopHost.Bold = boldFace; DesktopHost.Wm2Title = lucBold; DesktopHost.Menu = lucReg }
        bufFrozenRelease fontPack
        result

let private emitDualFrame (idx: int) =
    putS "[DUAL-FRAME "
    putc (48 + (idx / 100) % 10)
    putc (48 + (idx / 10) % 10)
    putc (48 + idx % 10)
    putS "]\n"

let start
    (displayLane: struct (GpuPort * GpuServerPort))
    (themeName: string)
    (gate: Ring3Gate)
    (wallClock: int64)
    (fontPack: FrozenBuf) : unit =
    let struct (displayClient, _) = displayLane
    let struct (leftCli, leftSrv) = wireWindow "es2gears (OpenGL ES 2.0)" 0 0 true
    let struct (rightCli, rightSrv) = wireWindow "vkcube (Vulkan 1.1)" 0 0 true
    let struct (leftElfRaw, leftElfSizeRaw) = fwBootPages "opt/fsc/pal-guest" 16384<pages>
    let leftElf =
        if leftElfRaw <> noFrozenBuf then leftElfRaw
        elif leftElfSizeRaw = -1<bytes> then fwBootObject "opt/fsc/pal-guest" (16384 * 4096)
        else noFrozenBuf
    let leftElfSize = if leftElf <> noFrozenBuf then bufFrozenLength leftElf * 1<bytes> else 0<bytes>
    let struct (rightElfRaw, rightElfSizeRaw) = fwBootPages "opt/fsc/pal-guest2" 16384<pages>
    let rightElf =
        if rightElfRaw <> noFrozenBuf then rightElfRaw
        elif rightElfSizeRaw = -1<bytes> then fwBootObject "opt/fsc/pal-guest2" (16384 * 4096)
        else noFrozenBuf
    let rightElfSize = if rightElf <> noFrozenBuf then bufFrozenLength rightElf * 1<bytes> else 0<bytes>
    putS "[DUAL-DEMO] boot leftElf="
    putd (if leftElf <> noFrozenBuf then int leftElfSize else -1)
    putS " rightElf="
    putd (if rightElf <> noFrozenBuf then int rightElfSize else -1)
    putS " theme="
    putS themeName
    nl ()
    if leftElf = noFrozenBuf || rightElf = noFrozenBuf then
        putS "[DUAL-DEMO] FAIL: missing opt/fsc/pal-guest or opt/fsc/pal-guest2\n"
        gpuClosePort displayClient
        gpuClosePort leftCli
        gpuClosePort rightCli
        gpuCloseServerPorts [| leftSrv; rightSrv |]
        if leftElf <> noFrozenBuf then bufFrozenRelease leftElf
        if rightElf <> noFrozenBuf then bufFrozenRelease rightElf
    else
        let leftReady = ringCreate 4
        let rightReady = ringCreate 4
        let leftGo = ringCreate 4
        let rightGo = ringCreate 4
        let deskProc (disp: GpuPort, srv0: GpuServerPort, srv1: GpuServerPort, fp: FrozenBuf, wc: int64, theme: string) =
            let uiFonts = loadDualUiFonts fp
            // The panel takes its layout from the active theme.
            gpuApplyTheme theme |> ignore
            let panel = OsPanel.create 1280 800 wc uiFonts 0 [| ("es2gears", "GLES2"); ("vkcube", "Vulkan") |]
            // Both apps are already running, so the launcher only selects their
            // windows. These are the window titles, in menu order.
            let titles = [| "es2gears (OpenGL ES 2.0)"; "vkcube (Vulkan 1.1)" |]
            let panelAction (action: OsPanel.Action) : HostedOverlayAction =
                match action with
                | OsPanel.FocusWindow sid -> OverlayFocusWindow sid
                | OsPanel.SelectSource id -> OverlaySelectSource id
                | OsPanel.SwitchWorkspace workspace -> OverlaySwitchWorkspace workspace
                | OsPanel.LaunchApp idx when idx >= 0 && idx < titles.Length ->
                    OverlayFocusOrOpen(titles.[idx], (fun () -> ()), (fun () -> None))
                | _ -> OverlayNone
            let overlay: HostedOverlay =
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
                  SetWorkspace = fun workspace -> OsPanel.setWorkspace panel workspace
                  SetReducedMotion = fun reduced -> OsPanel.setReducedMotion panel reduced
                  Dismiss = fun () -> OsPanel.dismiss panel
                  Resize = fun w h -> OsPanel.setSize panel w h
                  UpdateWindows = fun rawTabs ->
                      let tabs = Array.init rawTabs.Length (fun i -> let (sid, title, focused) = rawTabs.[i] in ({ Sid = sid; Title = title; Focused = focused }: OsPanel.WindowTab))
                      OsPanel.updateWindows panel tabs
                  Tick = fun recording source ->
                      OsPanel.setSource panel source
                      OsPanel.setRecording panel recording
                      OsPanel.tick panel || panel.Dirty
                  IsAnimating = fun () -> OsPanel.isAnimating panel
                  OnBoot = fun () -> [| Some srv0; Some srv1 |]
                  Wakes = [||]
                  MachineRenders = None }
            putS "[DUAL-DEMO] desktop ready\n"
            gpuHostedDesktop disp 1280 800 false uiFonts theme overlay None
        let deskAbort child =
            endpointAbort child
            if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
        let deskPid =
            spawnWithWiring "dual-desktop" 0 (gpuLiveDesktopHeap 0L 1280 800) 524288L<bytes>
                (fun child ->
                    let d = gpuMovePort displayClient child
                    let s0 = gpuMoveServerPort leftSrv child
                    let s1 = gpuMoveServerPort rightSrv child
                    let fpOk = fontPack = noFrozenBuf || bufFrozenShare fontPack child
                    if gpuPortAvailable d && fpOk then Some (d, s0, s1, fontPack, wallClock, themeName)
                    else None)
                deskProc deskAbort
        if int64 deskPid = 0L then
            putS "[DUAL-DEMO] FAIL: dual-desktop spawn\n"
        // Give desktop + OsPanel a moment to finish initial configure & paint.
        let syncWorker (lr: int, rr: int, lg: int, rg: int) =
            let mutable running = true
            let mutable leftAlive = true
            let mutable rightAlive = true
            let mutable frame = 0
            while running && frame < 80 do
                let lf = if leftAlive then sync (Recv lr) 0 else -1
                if lf < 0 then leftAlive <- false
                let rf = if rightAlive then sync (Recv rr) 0 else -1
                if rf < 0 then rightAlive <- false
                if not leftAlive || not rightAlive then
                    putS "[DUAL-DEMO] peer exited early at frame="
                    putd frame
                    nl ()
                    running <- false
                else
                    // Let compositor flush both freshly presented windows onto VirGL scanout.
                    syncUntil Never (deadlineInMs 120L<ms>) |> ignore
                    emitDualFrame frame
                    // Hold frame steady for deterministic host import capture.
                    syncUntil Never (deadlineInMs 320L<ms>) |> ignore
                    frame <- frame + 1
                    ringTryWriteWake lg frame |> ignore
                    ringTryWriteWake rg frame |> ignore
            // -1 means NOT_READY and cannot carry an end-of-stream signal.
            if leftAlive then ringTryWriteWake lg -2 |> ignore
            if rightAlive then ringTryWriteWake rg -2 |> ignore
            if frame >= 80 then
                putS "[DUAL-DEMO] DONE PASS frames="
                putd frame
                nl ()
        spawnWithWiring "dual-sync" 0 (heapSize 4194304L<bytes>) 65536L<bytes>
            (fun _ -> Some (leftReady, rightReady, leftGo, rightGo))
            syncWorker (fun _ -> ()) |> ignore
        let winWorker (label: string, title: string, delayMs: int64, wx: int, wy: int, ww: int, wh: int, g: Ring3Gate, elf: FrozenBuf, elfSz: int<bytes>, port: GpuPort, readyR: int, goR: int) =
            if elf <> noFrozenBuf then bufFrozenTake elf |> ignore
            syncUntil Never (deadlineInMs (delayMs * 1L<ms>)) |> ignore
            match RawSurface.openClientAt port wx wy ww wh with
            | None ->
                putS "[DUAL-DEMO] FAIL openClientAt "; putS label; nl ()
                if elf <> noFrozenBuf then bufFrozenRelease elf
                ringTryWriteWake readyR -2 |> ignore
            | Some surf ->
                RawSurface.setTitle surf title |> ignore
                putS "[DUAL-DEMO] window open "; putS label; putS " title="; putS title; nl ()
                let mutable count = 0
                let mutable peerAlive = true
                let presentFn (px: byte[]) (w: int) (h: int) : bool =
                    let ok = RawSurface.presentBgra32 surf px w h
                    if ok && count = 0 then
                        putS "[DUAL-DEMO] first present "; putS label; nl ()
                    if ok && peerAlive && count < 80 then
                        ringTryWriteWake readyR count |> ignore
                        let go = sync (Recv goR) 0
                        if go < 0 then peerAlive <- false
                        count <- count + 1
                    ok
                PalProbe.runWithGpuWindow g elf elfSz presentFn 2000000
                putS "[DUAL-DEMO] window done "; putS label; putS " frames="; putd count; nl ()
                RawSurface.retire surf
                ringTryWriteWake readyR -2 |> ignore
        let leftAbort child =
            if leftElf <> noFrozenBuf then bufFrozenReclaim leftElf child
            endpointAbort child
        let rightAbort child =
            if rightElf <> noFrozenBuf then bufFrozenReclaim rightElf child
            endpointAbort child
        // Symmetric 1280x800 wm2 placement (left inset=25, top inset=8, border=7, OsPanel=28):
        //   es2gears (384x384): outer (106,214)..(522,613) -> content (131,222)
        //   vkcube   (512x384): outer (630,214)..(1174,613) -> content (655,222)
        spawnWithWiring "dual-gles" 0 (heapSize 268435456L<bytes>) 131072L<bytes>
            (fun child ->
                let moved = gpuMovePort leftCli child
                if gpuPortAvailable moved && leftElf <> noFrozenBuf && bufFrozenShare leftElf child then
                    Some ("es2gears", "es2gears (OpenGL ES 2.0)", 800L, 131, 222, 384, 384, gate, leftElf, leftElfSize, moved, leftReady, leftGo)
                else None)
            winWorker leftAbort |> ignore
        spawnWithWiring "dual-vk" 0 (heapSize 268435456L<bytes>) 131072L<bytes>
            (fun child ->
                let moved = gpuMovePort rightCli child
                if gpuPortAvailable moved && rightElf <> noFrozenBuf && bufFrozenShare rightElf child then
                    Some ("vkcube", "vkcube (Vulkan 1.1)", 1600L, 655, 222, 512, 384, gate, rightElf, rightElfSize, moved, rightReady, rightGo)
                else None)
            winWorker rightAbort |> ignore
        if leftElf <> noFrozenBuf then bufFrozenRelease leftElf
        if rightElf <> noFrozenBuf then bufFrozenRelease rightElf
