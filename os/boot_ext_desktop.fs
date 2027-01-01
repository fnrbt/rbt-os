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

let bootClock (cmos: IoPort) : int64 = Rtc.bootClock cmos
let uacTestStart (client: AudioClient) gate : unit = UacTest.uacTestStart client gate
let hdaTestStart (client: AudioClient) gate : unit = HdaTest.hdaTestStart client gate
let ndTestBoot (app: NetEndpoint) (dummy: NdPort) restart : unit = NdTest.ndTestBoot app dummy restart
let hvNetTestBoot (vm0: NetEndpoint) (vm1: NetEndpoint) : unit = HvNetTest.hvNetTestBoot vm0 vm1
let lineTestStart () : unit = LineTest.lineTestStart ()
let wifiBoot (iwlNet: NdPort) (mtNet: NdPort) (rtwNet: NdPort) (brcmNet: NdPort) (app: NetEndpoint) (iwlFw: FwPort) (mtFw: FwPort) (rtwFw: FwPort) (brcmFw: FwPort) iwlRoute mtRoute rtwRoute brcmRoute : unit =
    WifiTest.wifiBoot iwlNet mtNet rtwNet brcmNet app iwlFw mtFw rtwFw brcmFw iwlRoute mtRoute rtwRoute brcmRoute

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

let private envProcessWorker (gate: Ring3Gate) : unit = EnvProcessProbe.run gate
let private envCpuWorker (gate: Ring3Gate) : unit =
    putS (if CpuProbe.run gate then "ENV-CPU PASS\n" else "ENV-CPU FAIL\n")
let private envBlockWorker (_gate: Ring3Gate) : unit =
    putS (if BlockProviderProbe.run () then "ENV-BLOCK PASS\n" else "ENV-BLOCK FAIL\n")
let private envWindowWorker (_gate: Ring3Gate) : unit =
    putS (if EnvWindowProbe.run () then "ENV-WINDOW PASS\n" else "ENV-WINDOW FAIL\n")
let private envLinkWorker (_gate: Ring3Gate) : unit =
    putS (if HvLinkProbe.run () then "ENV-LINK PASS\n" else "ENV-LINK FAIL\n")
let private envMemoryWorker (gate: Ring3Gate) : unit = EnvMemoryProbe.run gate

/// Run a probe in its own proc on the BSP: it needs a positive serial, which pid 0
/// lacks. `worker` must be a top-level function; the gate holds only raw addresses
/// and is copied into the child's heap as its root. Once spawned this never
/// returns, so the rest of boot does not run.
let private runEnvProbe (gate: Ring3Gate) ([<HeapEntry>] worker: Ring3Gate -> unit) : unit =
    let id : ProcIdentity =
        spawnWithWiring "env-probe" 0 (heapSize 67108864L<bytes>) 524288L<bytes>
            (fun _ -> Some gate) worker ignore
    if id = 0L<procidentity> then putS "[ENV-PROBE] FAIL: spawn\n"
    else procSchedule 0

let userProcessProbe (gate: Ring3Gate) : unit =
    if fwcfgFind "opt/rbt-os/env-process" <> 0 then runEnvProbe gate envProcessWorker
    elif fwcfgFind "opt/rbt-os/env-vm" <> 0 then EnvVmProbe.run ()
    elif fwcfgFind "opt/rbt-os/env-cpu" <> 0 then runEnvProbe gate envCpuWorker
    elif fwcfgFind "opt/rbt-os/env-block" <> 0 then runEnvProbe gate envBlockWorker
    elif fwcfgFind "opt/rbt-os/env-window" <> 0 then runEnvProbe gate envWindowWorker
    elif fwcfgFind "opt/rbt-os/env-link" <> 0 then runEnvProbe gate envLinkWorker
    elif fwcfgFind "opt/rbt-os/env-memory" <> 0 then runEnvProbe gate envMemoryWorker
    elif fwcfgFind "opt/rbt-os/env-device" <> 0 then DeviceGrantProbe.run gate
    else UserProcessProbe.run gate
let nativeDevice (exchange: Wire.Frame -> Wire.Frame option) : bool = DeviceDriver.guest exchange
let nativeGeneration (gate: Ring3Gate) (transport: Wire.Transport) : bool =
    match GenerationRead.receive transport with
    | Some (_, bytes) -> EnvProcessCpu.runImage gate bytes
    | None -> false
let nativeCpu (gate: Ring3Gate) : bool = CpuProbe.run gate
let nativeBlock (role: Environment.Role) (port: Wire.Channel<unit>) : bool = BlockProvider.inspect role port
let nativeDesktop (gate: Ring3Gate) (window: Wire.Channel<unit>) (storage: Wire.Channel<unit> option) (generation: Wire.Transport option) (render: Wire.Channel<unit> option) : bool =
    NativeDesktop.run gate window storage generation render
// 64 MiB per semispace, plus the wallpaper budget: authenticating a signed 8 MiB
// compositor holds several temporary copies of it at once. The size is the one that
// WindowGuest.connect returns, before any fallback to the legacy viewport.
let nativeDesktopHeap () : HeapSize =
    let struct (width, height) = ShellWire.decodeViewport (bootNativeViewport ())
    gpuLiveDesktopHeap 134217728L width height
let vmProbe (gate: Ring3Gate) : unit = BrowserVmSlots.runProbe gate
let capBench (gate: Ring3Gate) : unit = CapBench.run gate
let ntCapProbe () : unit = NtCapBridge.bootProbe () |> ignore
let pkgLoaderProbe (minter: RboMinter) : unit = PkgLoaderProbe.bootProbeWithMinter minter
let dinahShellProbe () : unit = DinahShell.bootProbe () |> ignore
let dinahRboProbe = Some Ring0DinahProbe.bootProbe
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

/// Optional wallpaper art. An object of any other size is dropped here.
let private readDesktopArt () : FrozenBuf[] =
    Array.init DesktopArt.count (fun art ->
        let source = fwBootObject ("opt/fsc/" + DesktopArt.fileName art) DesktopArt.sourceBytes
        if DesktopArt.valid source then source
        else
            bufFrozenRelease source
            noFrozenBuf)

let private rootPowerAction (act: OsPanel.PowerAction) : unit =
    match act with
    | OsPanel.PowerRestart ->
        putS "[PWR] desktop restart requested\n"
        bootLogFlushNow ()
        acpiReboot ()
    | OsPanel.PowerShutdown ->
        putS "[PWR] desktop shutdown requested\n"
        bootLogFlushNow ()
        acpiPoweroff ()

let startDesktopHome
    (displayLane: struct (GpuPort * GpuServerPort)) (themeName: string) (gate: Ring3Gate)
    (wallClock: int64) (netWeb: WebFactory) (browserCa: FrozenBuf) (fontPack: FrozenBuf)
    (fontFwHome: FwPort) (fontFwApps: FwPort)
    (vmLiveImage: FrozenBuf) (minter: RboMinter) (recPlan: RecPlan)
    (systemLinuxTriggerRing: int) (vmLiveUrl: bool)
    (renderInstall: SendEndpoint) (scene: Render.Port option)
    (machineRenders: Render.Factory option) : unit =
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
    let art = readDesktopArt ()
    let bootEnv: DesktopHome.BootEnv =
        { Display = displayClient
          Width = deskW
          Height = deskH
          ThemeName = if fwcfgFind "opt/fsc/theme" = 0 then "modern" else themeName
          Gate = gate
          WallClock = wallClock
          NetFactory = netWeb
          BrowserCa = browserCa
          FontPack = fontPack
          Art = art
          FontFwHome = fontFwHome
          FontFwApps = fontFwApps
          VmImage = vmLiveImage
          Vm = MachinesVm.boot ()
          SeedPackage = seedPkg
          DotnetAppElf = dnElf
          DotnetAppPkg = dnPkg
          DotnetAppTitle = dnTitle
          RboMinter = minter
          RecTrigger = recTrigger
          SystemLinuxTriggerRing = systemLinuxTriggerRing
          InitialUrl = initialUrl
          SshCfg = defaultSshCfg
          RenderInstall = renderInstall
          Scene = scene
          MachineRenders = machineRenders
          PowerAction = Some rootPowerAction }
    DesktopHome.start bootEnv |> ignore
    // Desktop Home now has its own references, or the spawn failed.
    DesktopArt.releaseAll art

let readBootDesktopArt () : FrozenBuf[] =
    readDesktopArt ()

let makeRootlessPrismOverlay (args: struct (int * int * DesktopHost.UiFonts option * string)) : HostedOverlay option =
    let struct (w, h, uiFonts, themeName) = args
    gpuApplyTheme themeName |> ignore
    let menuItems =
        [| ("PuTTY", "NT")
           ("Notepad++", "NT")
           ("SumatraPDF", "NT")
           ("Terminal", "OS")
           ("Files", "OS")
           ("Browser", "OS") |]
    let rtcSec = ArchBoot.wallClockSeconds ()
    let clockOffsetMs = if rtcSec > 1700000000L then rtcSec * 1000L else 1767176640000L
    let panel = OsPanel.create w h clockOffsetMs uiFonts 0 menuItems
    let appsW = int (Rbt.Renderer.Text.measureWidthWithFallback panel.BoldFonts 13.0 "Apps")
    let panelAction (action: OsPanel.Action) : HostedOverlayAction =
        match action with
        | OsPanel.FocusWindow sid -> OverlayFocusWindow sid
        | OsPanel.SelectSource id -> OverlaySelectSource id
        | OsPanel.SwitchWorkspace ws -> OverlaySwitchWorkspace ws
        | _ -> OverlayNone
    putS "[PRISM-BAR] OsPanel enabled on rootless NT desktop appsW="; putd appsW
    putS " art0="; putd (if DesktopArt.has 0 then 1 else 0); nl ()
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

let dualGpu = Some DualGpuDemo.start
let sshServer = if ArchHw.isArm64 then None else Some Sshd.start

let bootForeignApp (gate: Ring3Gate) (withSurface: bool) (client: GpuPort) : unit =
    ForeignApp.boot gate withSurface client

/// Start the direct shared-.text Rbt.Gpu render host with `count` lanes.
let startRenderWorker (_gate: Ring3Gate) (count: int) : Render.Port[] =
    DirectGpuHost.startLanes count

/// True if this machine boots an installed, signed desktop.
let renderEnrolled () : bool = PackageDeployment.enrolled ()

/// Start the direct shared-.text Rbt.Gpu render host for an installed desktop.
/// Returns the optional pure-code Rbt.Gpu.rbo validation channel, the root compositor's
/// lane, Desktop Home's lane, and the factory for more lanes.
let startInstalledRender (_gate: Ring3Gate)
    : struct (SendEndpoint * Render.Port option * Render.Port option * Render.Factory option) =
    DirectGpuHost.startInstalled ()

/// The virgl3d probe's one Render/1 frame, made by scripts/render_probe_3d.fsx.
/// Empty if it is missing, malformed or over 64 KiB.
let readRenderScene () : byte[] =
    let source = fwBootObject "opt/fsc/render-scene" 65536
    let length = bufFrozenLength source
    let scene = if Render.validEnvelopeLength length then bufFrozenBytes source length else None
    bufFrozenRelease source
    match scene with
    | Some bytes -> bytes
    | None -> Array.zeroCreate<byte> 0

// One outbound TCP destination for the engine: exactly 6 bytes, big-endian
// IPv4 then port. Anything absent or malformed grants nothing.
let private readEngineTcp (profile: int) (network: WebFactory) : (WebFactory * uint32 * int) option =
    if profile <> 10 || not (netWebFactoryValid network) || fwcfgFind "opt/fsc/engine-screen" = 0 then None
    elif fwcfgFind "opt/fsc/nt-egress-any" <> 0 then Some (network, 0u, 0)
    else
        let file = hvFwcfgFile "opt/fsc/engine-tcp"
        if file = 0L || (file >>> 16) <> 6L then None
        else
            fwcfgSel (int (file &&& 0xFFFFL))
            let ip = uint32 (fwcfgBE 4)
            let port = fwcfgBE 2
            let first = int (ip >>> 24)
            // Rejects 0/8 (including 0.0.0.0), multicast and reserved space.
            if first = 0 || first >= 224 || port = 0 then None
            else Some (network, ip, port)

let startPager (gate: Ring3Gate) (media: FrozenBuf) (size: int<bytes>) (profile: int) (left: GpuPort) (right: GpuPort) (diskBoot: ((int * int * int) * RecvEndpoint) option) (clients: GpuPort[]) (wave: PcmClientPipe option) (network: WebFactory) (gamepadInput: struct (RecvEndpoint * int)) : unit =
    // Only the engine profile takes desktop services.
    let engine = profile = 10
    let lanes : Render.Port[] =
        if not engine || clients.Length = 0 then [||]
        else DirectGpuHost.startLanes clients.Length
    // Without a worker the desktop still boots, with no GPU clients to grant.
    let granted : GpuPort[] =
        if lanes.Length > 0 then clients
        else
            for port in clients do gpuClosePort port
            [||]
    let pipe : PcmClientPipe option =
        if engine then wave
        else
            match wave with
            | Some q ->
                endpointCloseSend q.Submit |> ignore
                endpointCloseRecv q.Complete |> ignore
            | None -> ()
            None
    umPagerStart gate media size profile left right diskBoot granted lanes pipe (readEngineTcp profile network)
        (DesktopResources.wire profile network gamepadInput None)

let startNt (gate: Ring3Gate) (media: FrozenBuf) (size: int<bytes>) (client: FrozenBuf) (clientSize: int<bytes>) : unit =
    umNtStart gate media size client clientSize

let startWin (gate: Ring3Gate) (left: GpuPort) (right: GpuPort) (client: FrozenBuf) (clientSize: int<bytes>) : unit =
    let struct (a, b) = DirectGpuHost.start ()
    umWinStart gate left right client clientSize a b

let startWinApp (gate: Ring3Gate) (port: GpuPort) (media: FrozenBuf) (size: int<bytes>) (epoch: int64<ms>) (identity: int) : unit =
    umWinAppStart gate port media size epoch identity

/// Give an opted-in Home appliance direct shared-.text Rbt.Gpu VirGL execution
/// inside `hv-gpu` (zero proxy worker processes, zero ELFs).
let private wireVirglDirect (home: bool) (netGuests: NdPort[]) (hvInput: HvBootInput option)
    : HvBootInput option =
    match hvInput with
    | Some boot when boot.HomeAppliance && boot.Virgl ->
        let port =
            if not home || (netGuests.Length > 0 && fwcfgFind "opt/fsc/hv/egress-any" = 0) || renderEnrolled () then None
            else DirectVirgl.create ()
        putS (if port.IsSome then "[DIRECT-VIRGL] direct port wired\n" else "[DIRECT-VIRGL] direct port denied\n")
        Some { boot with VirglWorker = port }
    | _ -> hvInput

let startHomeOrRootEnv
    (home: bool) (directEditor: bool) (nativeApps: bool) (rootEnv: bool) (rootPair: bool)
    (widget: bool) (web: bool) (liveWeb: bool) (homeLinux: bool) (storageStarted: int)
    (appFile: int64) (initialLane: struct (GpuPort * GpuServerPort)) (widgetLane: struct (GpuPort * GpuServerPort))
    (nativeLane: struct (GpuPort * GpuServerPort)) (webLane: struct (GpuPort * GpuServerPort))
    (rootApps: RootApps) (gate: Ring3Gate) (hvInput: HvBootInput option)
    (hvDiskLabels: int * int * int) (hvReceive: RecvEndpoint) (netGuests: NdPort[])
    (netWeb: WebFactory) (browserImage: FrozenBuf) (decoderImage: FrozenBuf)
    (browserCa: FrozenBuf) (browserAudio: BrowserAudio option) (wallClock: int64)
    (initialFreePages: int) (themeName: string) : unit =
    if home || directEditor then
        if (home && directEditor) || nativeApps || (rootEnv && (widget || web)) then kernelPanic "choose one initial app"
        let struct (client, _) = initialLane
        let linux =
            if homeLinux then HvCompose.linux (wireVirglDirect home netGuests hvInput) hvDiskLabels hvReceive netGuests
            else None
        // Only Home launches the component which the document chooser serves.
        let exchangeId = if home && not directEditor then HvCompose.componentExchange linux else None
        let installs =
            if rootEnv then
                Some (RootEnv.installations (fwcfgFind "opt/fsc/revoke-document" <> 0) (fwcfgFind "opt/fsc/root-resource" <> 0) exchangeId)
            else None
        let grants: WebHost.Grants option =
            if liveWeb then Some { Network = netWeb; Decoder = decoderImage; TrustAnchors = browserCa; Audio = browserAudio }
            else None
        Home.start client directEditor installs gate linux browserImage grants wallClock initialFreePages themeName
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
