module BootExt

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
let wifiBoot (iwlNet: NdPort) (mtNet: NdPort) (app: NetEndpoint) (iwlFw: FwPort) (mtFw: FwPort) : unit =
    WifiTest.wifiBoot iwlNet mtNet app iwlFw mtFw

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
    (vmLiveImage: FrozenBuf) (minter: RboMinter) (recPlan: RecPlan)
    (coKernelTriggerRing: int) (vmLiveUrl: bool) : unit =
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
    let bootEnv: DesktopHome.BootEnv =
        { Display = displayClient
          Width = 1280
          Height = 800
          ThemeName = themeName
          Gate = gate
          WallClock = wallClock
          NetFactory = netWeb
          BrowserCa = browserCa
          FontPack = fontPack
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
