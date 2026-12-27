module BootExt

let startLogExport () = LogExport.start ()

// ============================================================================
// Full desktop/apps/browser/NT/probes boot extension (os/files_desktop.txt).
// ============================================================================

type RecPlan = Recorder.RecorderPlan option
type BrowserAudio = WebAudio.Factory
[<Struct>]
type RootApps = { Clients: GpuPort[]; Servers: GpuServerPort[] }

let audioTestGates (enabled: bool) =
    if enabled then HdaTest.audioTestGateCreate ()
    else struct (HdaTest.audioTestGateAbsent, HdaTest.audioTestGateAbsent)

let bootClock (cmos: IoPort) : int64 = DesktopHost.bootClock cmos
let uacTestStart (client: AudioClient) gate : unit = UacTest.uacTestStart client gate
let hdaTestStart (client: AudioClient) gate : unit = HdaTest.hdaTestStart client gate
let ndTestBoot (app: NetEndpoint) (dummy: NdPort) restart : unit = NdTest.ndTestBoot app dummy restart
let hvNetTestBoot (vm0: NetEndpoint) (vm1: NetEndpoint) : unit = HvNetTest.hvNetTestBoot vm0 vm1
let lineTestStart () : unit = LineTest.lineTestStart ()
let wifiBoot (iwlNet: NdPort) (mtNet: NdPort) (app: NetEndpoint) (iwlFw: FwPort) (mtFw: FwPort) iwlRoute mtRoute : unit =
    WifiTest.wifiBoot iwlNet mtNet app iwlFw mtFw iwlRoute mtRoute

let recPrepare () : RecPlan = Recorder.recPrepare ()
let recCaptureServer (plan: RecPlan) : CaptureServerPorts option = Recorder.recCaptureServer plan
let recBoot (plan: RecPlan) (vfsOut: int) : int = Recorder.recBoot plan vfsOut

let wireRootApps (enabled: bool) : RootApps =
    if enabled then
        let struct (clients, servers) = AppHost.wire ()
        { Clients = clients; Servers = servers }
    else { Clients = [||]; Servers = [||] }

let renderEnvironment () : CapRpc.Worker option = BoxProbe.renderEnvironment ()
let webAudioGrant (client: AudioClient) : BrowserAudio option = Some (WebAudio.grant client)

let componentStart (gate: Ring3Gate) : unit = umComponentStart gate
let readBrowserImage () : FrozenBuf = BrowserApp.readGuest ()
let readDecoderImage () : FrozenBuf = Media.readGuest ()
let readBrowserCa () : FrozenBuf = BrowserApp.readTrustAnchors ()
let readVmLiveImage () : FrozenBuf = VmProbe.readImage ()
let mediaBootProbe (gate: Ring3Gate) (decoder: FrozenBuf) : unit = Media.bootProbe gate decoder
let userProcessProbe (gate: Ring3Gate) : unit = UserProcessProbe.run gate
let vmProbe (gate: Ring3Gate) : unit = BrowserVmSlots.runProbe gate
let capBench (gate: Ring3Gate) : unit = CapBench.run gate
let ntCapProbe () : unit = NtCapBridge.bootProbe () |> ignore
let pkgLoaderProbe (minter: RboMinter) : unit = PkgLoaderProbe.bootProbeWithMinter minter
let dinahShellProbe () : unit = DinahShell.bootProbe () |> ignore
let dinahRboProbe () : unit = Ring0DinahProbe.bootProbe ()
let sshfsProbe () : unit =
    match SshFs.bootProbe () with
    | Ok msg -> putS msg; nl ()
    | Error e -> putS "[SSHFS] FAIL: "; putS e; nl ()

let startWebAndSsh
    (vmLiveUrl: bool) (web: bool) (rootEnv: bool) (desktopHome: bool) (sshTerm: bool)
    (gate: Ring3Gate) (wallClock: int64) (webLane: struct (GpuPort * GpuServerPort))
    (sshLane: struct (GpuPort * GpuServerPort)) (netWeb: WebFactory)
    (browserCa: FrozenBuf) (fontPack: FrozenBuf) (vmLiveImage: FrozenBuf) (browserImage: FrozenBuf) : unit =
    if vmLiveUrl && not rootEnv && not desktopHome then
        let struct (client, _) = webLane
        BrowserApp.startVmLiveSized gate wallClock client netWeb browserCa fontPack vmLiveImage (BrowserApp.readVmUrl ()) 800 590 0 None |> ignore
    elif web && not rootEnv && not desktopHome then
        let struct (client, _) = webLane
        BrowserApp.startWithProfile gate wallClock client None browserImage
    if sshTerm then
        match SshTermApp.readBootConfig () with
        | Some cfg ->
            let monoBuf =
                if fontPack = noFrozenBuf then noFrozenBuf
                else
                    match Fonts.openCatalog fontPack with
                    | Some cat -> SshTermApp.selectMonoFont (Fonts.grant cat (Fonts.filterByGenerics [Fonts.Monospace]))
                    | None -> noFrozenBuf
            let struct (client, _) = sshLane
            let netOpt = if cfg.Host = "loopback" || cfg.Host = "demo" then None else Some netWeb
            SshTermApp.start client netOpt monoBuf cfg |> ignore
            if monoBuf <> noFrozenBuf then bufFrozenRelease monoBuf
        | None -> ()

let startDesktopHome
    (displayLane: struct (GpuPort * GpuServerPort)) (themeName: string) (gate: Ring3Gate)
    (wallClock: int64) (netWeb: WebFactory) (browserCa: FrozenBuf) (fontPack: FrozenBuf)
    (fontFwHome: FwPort) (fontFwApps: FwPort)
    (vmLiveImage: FrozenBuf) (minter: RboMinter) (recPlan: RecPlan)
    (coKernelTriggerRing: int) (vmLiveUrl: bool) : unit =
    if not (WifiMgr.prepare ()) then kernelPanic "Wi-Fi change subscriptions"
    let struct (displayClient, _) = displayLane
    let defaultSshCfg =
        match SshTermApp.readBootConfig () with
        | Some cfg -> cfg
        | None ->
            { SshTerm.Config.defaultConfig with
                User = "rbt"
                Host = "10.0.100.2"
                Port = 22
                Cols = 90
                Rows = 26
                HostKeyPin = SshTerm.Config.PinnedSha256 "SHA256:28jRfUxugm29n2vPTlHoTPglExhcOPop//JhcA0nxc8"
                Auth = SshTerm.Config.PasswordAuth "rbtos" }
    let initialUrl = if vmLiveUrl then BrowserApp.readVmUrl () else "http://10.0.100.20:8080/"
    let recTrigger = match recPlan with Some p -> p.Trigger | None -> 0
    let seedPkg = fwBootObject "opt/fsc/pkg-notes" 8388608
    let struct (dnElfRaw, dnElfSize) = fwBootPages "opt/fsc/dotnet-app" 16384<pages>
    let dnElf =
        if dnElfRaw <> noFrozenBuf then dnElfRaw
        elif dnElfSize = -1<bytes> then fwBootObject "opt/fsc/dotnet-app" (16384 * 4096)
        else noFrozenBuf
    let struct (dnPkgRaw, dnPkgSize) = fwBootPages "opt/fsc/dotnet-app-pkg" 24576<pages>
    let dnPkg =
        if dnPkgRaw <> noFrozenBuf then dnPkgRaw
        elif dnPkgSize = -1<bytes> then fwBootObject "opt/fsc/dotnet-app-pkg" (24576 * 4096)
        else noFrozenBuf
    let dnTitle =
        if dnElf <> noFrozenBuf then
            let s = PalProbe.readFwStringTrimmed "opt/fsc/dotnet-app-title" 63
            if s.Length > 0 then s else "Avalonia"
        else ""
    if fwcfgFind "opt/fsc/dotnet-app" <> 0 then
        putS "[DOTNET-APP] boot elf="; putd (if dnElf <> noFrozenBuf then bufFrozenLength dnElf else -1)
        putS " pkg="; putd (if dnPkg <> noFrozenBuf then bufFrozenLength dnPkg else -1)
        putS " title="; putS dnTitle; nl ()
    let gopW = if rtGopOk () then int (bootGopW ()) else 0
    let gopH = if rtGopOk () then int (bootGopH ()) else 0
    let deskW = if gopW > 0 then min gopW 3840 elif gpuFbWidth > 0 then gpuFbWidth else 1280
    let deskH = if gopH > 0 then min gopH 2160 elif gpuFbHeight > 0 then gpuFbHeight else 800
    let bootEnv: DesktopHome.BootEnv =
        { Display = displayClient
          Width = deskW
          Height = deskH
          ThemeName = themeName
          Gate = gate
          WallClock = wallClock
          NetFactory = netWeb
          BrowserCa = browserCa
          FontPack = fontPack
          FontFwHome = fontFwHome
          FontFwApps = fontFwApps
          VmImage = vmLiveImage
          SeedPackage = seedPkg
          DotnetAppElf = dnElf
          DotnetAppPkg = dnPkg
          DotnetAppTitle = dnTitle
          RboMinter = minter
          RecTrigger = recTrigger
          CoKernelTriggerRing = coKernelTriggerRing
          InitialUrl = initialUrl
          SshCfg = defaultSshCfg }
    DesktopHome.start bootEnv |> ignore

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

let startDualGpuDemoDesktop
    (displayLane: struct (GpuPort * GpuServerPort))
    (themeName: string)
    (gate: Ring3Gate)
    (wallClock: int64)
    (fontPack: FrozenBuf) : unit =
    let struct (displayClient, _) = displayLane
    let struct (leftCli, leftSrv) = gpuWirePort true false false "es2gears (OpenGL ES 2.0)" 0 0 true
    let struct (rightCli, rightSrv) = gpuWirePort true false false "vkcube (Vulkan 1.1)" 0 0 true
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
            let panel = OsPanel.create 1280 800 wc uiFonts 0 [| ("es2gears", "GLES2"); ("vkcube", "Vulkan") |]
            let overlay: HostedOverlay =
                { TopInset = OsPanel.height
                  PopupBounds = fun () -> OsPanel.popupBounds panel
                  Blit = fun fb stride cx0 cy0 cx1 cy1 -> OsPanel.blit panel fb stride cx0 cy0 cx1 cy1
                  Captures = fun x y -> OsPanel.captures panel x y
                  Move = fun x y -> OsPanel.move panel x y
                  Button = fun x y isDown ->
                      match OsPanel.button panel x y isDown with
                      | OsPanel.NoAction -> OverlayNone
                      | OsPanel.FocusWindow sid -> OverlayFocusWindow sid
                      | _ -> OverlayNone
                  Dismiss = fun () -> OsPanel.dismiss panel
                  Resize = fun w h -> OsPanel.setSize panel w h
                  UpdateWindows = fun rawTabs ->
                      let tabs = Array.init rawTabs.Length (fun i -> let (sid, title, focused) = rawTabs.[i] in ({ Sid = sid; Title = title; Focused = focused }: OsPanel.WindowTab))
                      OsPanel.updateWindows panel tabs
                  Tick = fun recording ->
                      OsPanel.setRecording panel recording
                      OsPanel.tick panel || panel.Dirty
                  OnBoot = fun () -> [| Some srv0; Some srv1 |]
                  Wakes = [||] }
            putS "[DUAL-DEMO] desktop ready\n"
            gpuHostedDesktop disp 1280 800 false uiFonts theme overlay
        let deskAbort child =
            endpointAbort child
            if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
        let deskPid =
            spawnWithWiring "dual-desktop" 0 (heapSize 33554432L<bytes>) 524288L<bytes>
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

let bootForeignApp (gate: Ring3Gate) (withSurface: bool) (client: GpuPort) : unit =
    ForeignApp.boot gate withSurface client

let startPager (gate: Ring3Gate) (media: FrozenBuf) (size: int<bytes>) (profile: int) (left: GpuPort) (right: GpuPort) (diskBoot: ((int * int * int) * RecvEndpoint) option) : unit =
    umPagerStart gate media size profile left right diskBoot

let startNt (gate: Ring3Gate) (media: FrozenBuf) (size: int<bytes>) (client: FrozenBuf) (clientSize: int<bytes>) : unit =
    umNtStart gate media size client clientSize

let startWin (gate: Ring3Gate) (left: GpuPort) (right: GpuPort) (client: FrozenBuf) (clientSize: int<bytes>) : unit =
    umWinStart gate left right client clientSize

let startWinApp (gate: Ring3Gate) (port: GpuPort) (media: FrozenBuf) (size: int<bytes>) (epoch: int64<ms>) (identity: int) : unit =
    umWinAppStart gate port media size epoch identity

let startHomeOrRootEnv
    (home: bool) (directEditor: bool) (nativeApps: bool) (rootEnv: bool) (rootPair: bool)
    (widget: bool) (web: bool) (liveWeb: bool) (homeLinux: bool) (storageStarted: int)
    (appFile: int64) (initialLane: struct (GpuPort * GpuServerPort)) (widgetLane: struct (GpuPort * GpuServerPort))
    (nativeLane: struct (GpuPort * GpuServerPort)) (webLane: struct (GpuPort * GpuServerPort))
    (rootApps: RootApps) (gate: Ring3Gate) (hvInput: HvBootInput option)
    (hvDiskLabels: int * int * int) (hvReceive: RecvEndpoint) (netGuests: NdPort[])
    (netWeb: WebFactory) (browserImage: FrozenBuf) (decoderImage: FrozenBuf)
    (browserCa: FrozenBuf) (browserAudio: BrowserAudio option) (wallClock: int64)
    (initialFreePages: int) : unit =
    if home || directEditor then
        if (home && directEditor) || nativeApps || (rootEnv && (widget || web)) then kernelPanic "choose one initial app"
        let struct (client, _) = initialLane
        let installs =
            if rootEnv then Some (RootEnv.installations (fwcfgFind "opt/fsc/revoke-document" <> 0) (fwcfgFind "opt/fsc/root-resource" <> 0))
            else None
        let linux = if homeLinux then HvCompose.linux hvInput hvDiskLabels hvReceive netGuests else None
        let grants: WebHost.Grants option =
            if liveWeb then Some { Network = netWeb; Decoder = decoderImage; TrustAnchors = browserCa; Audio = browserAudio }
            else None
        Home.start client directEditor installs gate linux browserImage grants wallClock initialFreePages
    elif rootEnv then
        if storageStarted = 0 then kernelPanic "root storage unavailable"
        if (if rootPair then 1 else 0) + (if web then 1 else 0) + (if nativeApps then 1 else 0) <> 1 then
            kernelPanic "choose one root desktop"
        let memory = fwcfgFind "opt/fsc/ephemeral" <> 0
        if rootPair then
            let struct (left, _) = widgetLane
            let struct (right, _) = nativeLane
            RootEnv.startPair gate left right
        elif web then
            let struct (client, _) = webLane
            RootEnv.startBrowser gate wallClock client memory browserImage
        else
            RootEnv.startApps rootApps.Clients (AppHost.readPages appFile) memory (fwcfgFind "opt/fsc/revoke-document" <> 0)

let ipcBenchBoot (cpus: int) : unit = IpcBench.ipcBenchBoot cpus
let bufRegionTestBoot () : unit = BufRegionTest.bufRegionTestBoot ()
let facetLabBoot () : unit = FacetLab.boot ()
let appProbeBoot () : unit = AppProbe.boot ()
let boxProbeBoot () : unit = BoxProbe.boot ()
