module AppCatalog

// Stateless app / installation / environment model.
// The kernel never names or manages applications; a Home/Environment owns
// its Installation[] catalog and delegates an explicit handed-in GpuPort
// window plus attenuated capability grants to each launched instance.

type AppId =
    | BrowserAppId
    | ContainersAppId
    | DinahReplAppId
    | SshTermAppId
    | MobileHomeAppId

type Installation =
    { Id: int
      Label: string
      Badge: string
      App: AppId
      DefaultW: int
      DefaultH: int
      InitialArg: string }

type HomeEnv =
    { Gate: Ring3Gate
      WallClock: int64
      NetFactory: WebFactory option
      BrowserCa: FrozenBuf
      FontPack: FrozenBuf
      MonoFontBuf: FrozenBuf
      VmImage: FrozenBuf
      ContainersCfg: ContainersSvc.Config
      SshCfg: SshTerm.Config.SshTargetConfig
      LaunchRing: int
      BrowserNavRing: int }

// Launch codes shared between Desktop Home panel, Dinah REPL, Wisp Container
// View, and Mobile Home (100..103 = Mobile Home child portrait slots).
[<Literal>]
let cmdBrowser = 1
[<Literal>]
let cmdContainers = 2
[<Literal>]
let cmdDinahRepl = 3
[<Literal>]
let cmdSshTerm = 4
[<Literal>]
let cmdMobileHome = 5

[<Literal>]
let cmdMobileBrowser = 100
[<Literal>]
let cmdMobileContainers = 101
[<Literal>]
let cmdMobileDinahRepl = 102
[<Literal>]
let cmdMobileSshTerm = 103

let defaultInstallations (initialUrl: string) : Installation[] =
    [| { Id = cmdBrowser; Label = "Browser"; Badge = "Web"; App = BrowserAppId; DefaultW = 800; DefaultH = 590; InitialArg = initialUrl }
       { Id = cmdContainers; Label = "Containers"; Badge = "Dinah"; App = ContainersAppId; DefaultW = 740; DefaultH = 480; InitialArg = "" }
       { Id = cmdDinahRepl; Label = "Dinah REPL"; Badge = "CapRpc"; App = DinahReplAppId; DefaultW = 760; DefaultH = 480; InitialArg = "" }
       { Id = cmdSshTerm; Label = "SSH Terminal"; Badge = "Linux"; App = SshTermAppId; DefaultW = 760; DefaultH = 490; InitialArg = "" }
       { Id = cmdMobileHome; Label = "Mobile Home"; Badge = "Nested"; App = MobileHomeAppId; DefaultW = MobileHome.winW; DefaultH = MobileHome.winH; InitialArg = "" } |]

let findInstallation (catalog: Installation[]) (id: int) : Installation option =
    let mutable found = None
    for i = 0 to catalog.Length - 1 do
        if catalog.[i].Id = id then found <- Some catalog.[i]
    found

// Dispatch a stateless application into its explicitly handed-in window.
let launch (env: HomeEnv) (inst: Installation) (handedWindow: GpuPort) (w: int) (h: int) (mobileChildren: GpuServerPort[]) : ProcIdentity =
    match inst.App with
    | BrowserAppId ->
        match env.NetFactory with
        | Some net ->
            let url = if inst.InitialArg <> "" then inst.InitialArg else "http://10.0.100.20:8080/"
            BrowserApp.startVmLiveSized env.Gate env.WallClock handedWindow net env.BrowserCa env.FontPack env.VmImage url w h env.BrowserNavRing
        | None ->
            gpuClosePort handedWindow
            0L<procidentity>
    | ContainersAppId ->
        let cEnv: DinahWispApp.Env =
            { NetFactory = env.NetFactory
              ContainersCfg = env.ContainersCfg
              LaunchRing = env.LaunchRing
              FontsBuf = env.FontPack }
        DinahWispApp.start handedWindow w h cEnv
    | DinahReplAppId ->
        let rEnv: DinahReplApp.Env =
            { NetFactory = env.NetFactory
              ContainersCfg = env.ContainersCfg
              SshHost = env.SshCfg.Host
              SshPort = env.SshCfg.Port
              SshUser = env.SshCfg.User
              SshPass = ""
              LaunchRing = env.LaunchRing
              MonoBuf = env.FontPack
              InitialCommands = [| "vars"; "ctrs.ps()"; "sshfs.ls(\"/\")" |] }
        DinahReplApp.start handedWindow w h rEnv
    | SshTermAppId ->
        let netOpt =
            if env.SshCfg.Host = "loopback" || env.SshCfg.Host = "demo" then None
            else env.NetFactory
        SshTermApp.startSized handedWindow netOpt env.MonoFontBuf env.SshCfg w h
    | MobileHomeAppId ->
        let mEnv: MobileHome.Env =
            { ClockOffsetMs = env.WallClock
              FontPack = env.FontPack
              LaunchRing = env.LaunchRing }
        MobileHome.start handedWindow mobileChildren mEnv
