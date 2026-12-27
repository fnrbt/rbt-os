module DesktopHome

// Root Home app — NOT special, NOT inside os/kernel.fs.
//
// Receives only a generic BootEnv (one full-screen undecorated Display GpuPort
// plus generic root capabilities), builds the root AppManager/1 provider,
// runs the wm2 hosted compositor + dynamic OsPanel, and launches apps (including
// recursive MobileHome) strictly by passing dynamically minted GpuPorts through
// AppManager/1.

open Units
open Base
open Page
open Ipc
open Net
open Proc
open Rbt.Renderer

type BootEnv =
    { Display: GpuPort
      Width: int
      Height: int
      ThemeName: string
      Gate: Ring3Gate
      WallClock: int64
      NetFactory: WebFactory
      BrowserCa: FrozenBuf
      FontPack: FrozenBuf
      FontFwHome: FwPort
      FontFwApps: FwPort
      VmImage: FrozenBuf
      SeedPackage: FrozenBuf
      DotnetAppElf: FrozenBuf
      DotnetAppPkg: FrozenBuf
      DotnetAppTitle: string
      RboMinter: RboMinter
      RecTrigger: int
      CoKernelTriggerRing: int
      InitialUrl: string
      SshCfg: SshTerm.Config.SshTargetConfig }

type private ProviderState =
    { Gate: Ring3Gate
      WallClock: int64
      NetFactory: WebFactory
      BrowserCa: FrozenBuf
      mutable FontPack: FrozenBuf
      FontFw: FwPort
      VmImage: FrozenBuf
      SeedPackage: FrozenBuf
      DotnetAppElf: FrozenBuf
      DotnetAppPkg: FrozenBuf
      DotnetAppTitle: string
      RboMinter: RboMinter
      ContainersCfg: ContainersSvc.Config
      SshCfg: SshTerm.Config.SshTargetConfig
      BrowserNavRing: int
      PendingLaunchRing: int
      CoKernelTriggerRing: int
      InitialUrl: string
      InitialLanes: AppManager.Lane[] }

let private panelProfiles : AppManager.ProfileInfo[] =
    [| { Id = "browser"; Label = "Browser"; Badge = "Net · TLS"; DefaultW = 800; DefaultH = 590 }
       { Id = "network"; Label = "Network"; Badge = "Wi-Fi"; DefaultW = NetworkApp.WinW; DefaultH = NetworkApp.WinH }
       { Id = "app-store"; Label = "App Store"; Badge = "Flathub"; DefaultW = AppStoreApp.StoreWinW; DefaultH = AppStoreApp.StoreWinH }
       { Id = "containers"; Label = "Containers"; Badge = "Containers/1"; DefaultW = 740; DefaultH = 480 }
       { Id = "dinah-repl"; Label = "Dinah REPL"; Badge = "CapRpc"; DefaultW = 760; DefaultH = 480 }
       { Id = "ssh-term"; Label = "SSH Terminal"; Badge = "SSH · PTY"; DefaultW = 760; DefaultH = 490 }
       { Id = "linux-mgr"; Label = "Linux Mgr"; Badge = "LinuxRun/1"; DefaultW = 780; DefaultH = 520 }
       { Id = "mobile-home"; Label = "Mobile Home"; Badge = "Nested"; DefaultW = MobileHome.winW; DefaultH = MobileHome.winH }
       { Id = "pkg-notes"; Label = "Notes (.rbo)"; Badge = "Packages/1"; DefaultW = 540; DefaultH = 380 }
       { Id = "logs"; Label = "Logs"; Badge = "System"; DefaultW = LogsApp.WinW; DefaultH = LogsApp.WinH } |]

[<Literal>]
let private CrashLogArg = 3

let private allProfiles : AppManager.ProfileInfo[] =
    panelProfiles

let private findAllProfileIndex (profileId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < allProfiles.Length do
        if allProfiles.[i].Id = profileId then found <- i
        i <- i + 1
    found

// Explicit least-privilege attenuation for Containers (only needs to activate Browser).
// Apps requesting AppManager/1 (such as MobileHome and Dinah REPL) get pass-through
// AppManager.allowAll lanes minted dynamically on launch.
let private isBrowserOnly (p: AppManager.ProfileInfo) = p.Id = "browser"

let private panelBadge (id: string) : string =
    match id with
    | "browser" -> "Web"
    | "network" -> "Wi-Fi"
    | "logs" -> "System"
    | "app-store" -> "Store"
    | "containers" -> "Dinah"
    | "dinah-repl" -> "CapRpc"
    | "ssh-term" -> "Linux"
    | "linux-mgr" -> "Linux"
    | "mobile-home" -> "Nested"
    | "pkg-notes" -> "RBO"
    | "dotnet-app" -> ".NET"
    | p when p.StartsWith("pwa:") -> "PWA"
    | _ -> "App"

let private windowOrigin (id: string) : struct (int * int) =
    match id with
    | "network" -> struct (360, 70)
    | "logs" -> struct (80, 44)
    | "app-store" -> struct (AppStoreApp.StoreOriginX, AppStoreApp.StoreOriginY)
    | "containers" -> struct (480, 60)
    | "dinah-repl" -> struct (240, 180)
    | "ssh-term" -> struct (420, 40)
    | "linux-mgr" -> struct (320, 80)
    | "mobile-home" -> struct (860, 32)
    | "pkg-notes" -> struct (120, 90)
    | "dotnet-app" -> struct (160, 60)
    | p when p.StartsWith("pwa:") -> struct (200, 52)
    | _ -> struct (0, 0)

// Non-capturing action sink so zero parent-heap pointers cross into linux-manager.
let private logLinuxAction (action: LinuxManagerApp.UiAction) : unit =
    match action with
    | LinuxManagerApp.CreatePersistent -> putS "[LINUX-MGR] action create_persistent\n"
    | LinuxManagerApp.CreateEphemeral -> putS "[LINUX-MGR] action create_ephemeral\n"
    | LinuxManagerApp.StartCompartment id -> putS "[LINUX-MGR] action start id="; putd id; nl ()
    | LinuxManagerApp.StopCompartment id -> putS "[LINUX-MGR] action stop id="; putd id; nl ()
    | LinuxManagerApp.RollbackCompartment id -> putS "[LINUX-MGR] action rollback id="; putd id; nl ()
    | LinuxManagerApp.DeleteCompartment id -> putS "[LINUX-MGR] action delete id="; putd id; nl ()
    | LinuxManagerApp.SetMarkingColor (id, _) -> putS "[LINUX-MGR] action set_marking id="; putd id; nl ()
    | LinuxManagerApp.ToggleShareNix (id, _) -> putS "[LINUX-MGR] action toggle_share_nix id="; putd id; nl ()
    | LinuxManagerApp.ToggleToolchain (id, _, _) -> putS "[LINUX-MGR] action toggle_toolchain id="; putd id; nl ()
    | LinuxManagerApp.SyncNixClosures id -> putS "[LINUX-MGR] action sync_nix id="; putd id; nl ()
    | LinuxManagerApp.SetNetPolicy (id, _) -> putS "[LINUX-MGR] action set_net id="; putd id; nl ()
    | LinuxManagerApp.ToggleAudio (id, _) -> putS "[LINUX-MGR] action toggle_audio id="; putd id; nl ()
    | LinuxManagerApp.ToggleClipboard (id, _) -> putS "[LINUX-MGR] action toggle_clipboard id="; putd id; nl ()
    | LinuxManagerApp.GrantVfs (id, _, _) -> putS "[LINUX-MGR] action grant_vfs id="; putd id; nl ()
    | LinuxManagerApp.RevokeVfs (id, _) -> putS "[LINUX-MGR] action revoke_vfs id="; putd id; nl ()
    | LinuxManagerApp.LaunchFlatpak (appId, _) -> putS "[LINUX-MGR] action launch_flatpak "; putS appId; nl ()
    | LinuxManagerApp.NewFlatpakProfile appId -> putS "[LINUX-MGR] action new_flatpak_profile "; putS appId; nl ()
    | LinuxManagerApp.ResetFlatpakProfile (appId, _) -> putS "[LINUX-MGR] action reset_flatpak_profile "; putS appId; nl ()
    | LinuxManagerApp.OpenContainersApp -> putS "[LINUX-MGR] action open_containers\n"

let private loadUiFonts (fontPack: FrozenBuf) : DesktopHost.UiFonts option =
    if fontPack = noFrozenBuf then None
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
                        | Some bytes when Pcf.isPcfData bytes -> Some (Text.loadPcf bytes)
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
                        let registry = WebFont.create ()
                        let rh = WebFont.register registry regBytes
                        if rh < 3 then None
                        else
                            match WebFont.scalableFace registry rh with
                            | None -> None
                            | Some regFace ->
                                let boldFace =
                                    match Fonts.matchQuery view regInfo.Family 700 false with
                                    | Some bi ->
                                        match Fonts.readFace view bi.Handle with
                                        | Some bb ->
                                            let bh = WebFont.register registry bb
                                            if bh >= 3 then WebFont.scalableFace registry bh |> Option.defaultValue regFace
                                            else regFace
                                        | None -> regFace
                                    | None -> regFace
                                putS "[DESKTOP-HOME] UI fonts loaded (lucida="; putd (if lucBold.IsSome then 1 else 0); putS ")\n"
                                putS "[DESKTOP-HOME] panel scalable="; putS regInfo.Family
                                putS " regular="; putd (Text.fontId regFace); putS " bold="; putd (Text.fontId boldFace); nl ()
                                Some { DesktopHost.Regular = regFace; DesktopHost.Bold = boldFace; DesktopHost.Wm2Title = lucBold; DesktopHost.Menu = lucReg }
        bufFrozenRelease fontPack
        result

type private ProfileSlot =
    { Id: string
      mutable Provisioned: bool
      mutable Generation: int
      mutable ExtraCount: int
      mutable VolumeName: string
      mutable DirGrant: VfsScope.Grant option }

let private findSlot (slots: ResizeArray<ProfileSlot>) (profileId: string) : ProfileSlot option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < slots.Count do
        if slots.[i].Id = profileId then found <- Some slots.[i]
        i <- i + 1
    found

let private openDesktopDiskAdmin () : DiskAdmin.Registry * (unit -> unit) =
    let reg = DiskAdmin.createRegistry ()
    let cleanups = ResizeArray<unit -> unit>()
    let rootPartIdx = if partScanDone <> 0 then partFind PART_ROOT_JFS 0 else -1
    let rootDev = if rootPartIdx >= 0 then partDev rootPartIdx else -1
    for devIdx = 0 to bdevCount - 1 do
        let isRoot = (devIdx = rootDev) || (partScanDone = 0 && devIdx = 0)
        match DiskAdmin.ofRawBdev reg devIdx isRoot with
        | Some (_, cleanup) -> cleanups.Add cleanup
        | None -> ()
    let cleanupAll () =
        let mutable i = 0
        while i < cleanups.Count do
            cleanups.[i] ()
            i <- i + 1
    (reg, cleanupAll)

let private loadEspFonts (tag: string) (existing: FrozenBuf) (fw: FwPort) : FrozenBuf =
    if existing <> noFrozenBuf then
        if fwPortValid fw then fwClosePort fw
        existing
    elif not (fwPortValid fw) then noFrozenBuf
    else
        let client = fwClientOpen fw
        let h = fwLoad client "fonts.rbtf" 30000000
        fwClosePort fw
        if h > 0 then
            let fb = bufFreeze h
            if fb <> noFrozenBuf then
                putS tag; putS " loaded fonts.rbtf ("
                putd (bufFrozenLength fb); putS " B)\n"
                fb
            else
                putS tag; putS " fonts.rbtf freeze failed\n"
                bufRelease h
                noFrozenBuf
        else
            putS tag; putS " fonts.rbtf load failed err="; putd h; nl ()
            noFrozenBuf

let private providerRun (st: ProviderState) =
    bufCapStrict ()
    // Take ownership of frozen grants from bootstrap so we can re-share them
    // onward to every profile instance launched through AppManager/1.
    if st.BrowserCa <> noFrozenBuf then bufFrozenTake st.BrowserCa |> ignore
    if st.FontPack <> noFrozenBuf then bufFrozenTake st.FontPack |> ignore
    st.FontPack <- loadEspFonts "[PROFILES]" st.FontPack st.FontFw
    if st.VmImage <> noFrozenBuf then bufFrozenTake st.VmImage |> ignore
    if st.SeedPackage <> noFrozenBuf then bufFrozenTake st.SeedPackage |> ignore
    if st.DotnetAppElf <> noFrozenBuf then bufFrozenTake st.DotnetAppElf |> ignore
    if st.DotnetAppPkg <> noFrozenBuf then bufFrozenTake st.DotnetAppPkg |> ignore

    let me = currentProcIdentity ()
    let srv = AppManager.createServer me allProfiles st.InitialLanes
    let profileSvc = ProfileServices.createServer me
    if st.DotnetAppElf <> noFrozenBuf then
        let label = if st.DotnetAppTitle.Length > 0 then st.DotnetAppTitle else "Avalonia"
        AppManager.addCatalogItem srv
            { Id = "dotnet-app"
              Label = label
              Badge = ".NET"
              DefaultW = 960
              DefaultH = 640 }
        putS "[DOTNET-APP] registered menu item "; putS label; nl ()
    let linuxStore = LinuxCompartments.createStore ()
    LinuxCompartments.seedDefaultCompartments linuxStore
    let mutable coKernelWoken = false
    let installRing = ringCreate 2
    let coKernelHookOpt : LinuxCompartments.CoKernelHook option =
        if st.CoKernelTriggerRing = 0 && kIsNull (hvCoKernelBridgeGetActive ()) then None
        else
            Some
                { EnsureConnected = fun () ->
                      let ctl = hvCoKernelBridgeGetActive ()
                      if hvCoKernelBridgeConnected ctl then true
                      else
                          if st.CoKernelTriggerRing <> 0 && not coKernelWoken then
                              coKernelWoken <- true
                              putS "[APP-MGR] waking lazy Linux co-kernel\n"
                              ringTryWriteWake st.CoKernelTriggerRing 1 |> ignore
                          putS "[APP-MGR] waiting for lazy co-kernel port 5002...\n"
                          let ready = hvCoKernelWaitConnected (deadlineInMs 35000L<ms>)
                          putS (if ready then "[APP-MGR] co-kernel port 5002 CONNECTED\n" else "[APP-MGR] co-kernel port 5002 TIMEOUT\n")
                          ready
                  ArmInstall = fun () ->
                      let ctl = hvCoKernelBridgeGetActive ()
                      if installRing = 0 || kIsNull ctl then false
                      else
                          hvCoKernelInstallSubscribe ctl installRing
                          true
                  TakeInstall = fun () -> hvCoKernelInstallTake installRing
                  Transact = fun json timeoutMs ->
                      let ctl = hvCoKernelBridgeGetActive ()
                      if kIsNull ctl then LinuxCompartments.Err "co-kernel not connected"
                      else
                          match hvCoKernelBridgeTransact ctl json timeoutMs with
                          | Ok s -> LinuxCompartments.Ok s
                          | Error e -> LinuxCompartments.Err e
                  CloseWindow = fun () ->
                      let ctl = hvWaylandBridgeWindow ()
                      if ctl = 0L then false
                      else
                          hvWaylandBridgePushInput ctl 0x06000000
                          hvWaylandBridgePushInput ctl 0x0101001D
                          hvWaylandBridgePushInput ctl 0x01010010
                          hvWaylandBridgePushInput ctl 0x01000010
                          hvWaylandBridgePushInput ctl 0x0100001D
                          hvWaylandBridgeWaitClose ctl (deadlineInMs 1500L<ms>)
                          true }
    let linuxRpc = LinuxCompartments.createRpcServerWithCoKernel me linuxStore true coKernelHookOpt
    putS "[APP-MGR] LinuxRun/1 CapRpc server ready\n"
    let svcScratch = pageAllocK ()

    let blockPoolOpt =
        match BlockPool.formatAndOpen (BlockLease.createRamBackend 256) 32 with
        | BlockPool.Ok cat ->
            putS "[APP-MGR] BlockPool ready (256 blocks, max 32 volumes)\n"
            Some cat
        | BlockPool.Err _ ->
            putS "[APP-MGR] WARN BlockPool init failed\n"
            None

    let vfsProvider = VfsScope.createProvider (VfsScope.memStore ())
    let vfsRootOpt =
        match VfsScope.issueRootGrant vfsProvider 1L "" VfsScope.ReadWrite (1024L * 1024L) 256 with
        | VfsScope.Ok g ->
            VfsScope.mkdir g "profiles" |> ignore
            Some g
        | VfsScope.Err _ -> None

    // Root Packages/1 store backing dynamic .rbo apps (trusted provenance gate).
    let pkgStoreOpt =
        match Packages.createStore (BlockLease.createRamBackend 1280) 16 with
        | Packages.Ok store ->
            if st.SeedPackage <> noFrozenBuf then
                let pkgLen = bufFrozenLength st.SeedPackage
                match bufFrozenBytes st.SeedPackage pkgLen with
                | Some rboBytes ->
                    match Packages.beginStage store "pkg-notes" "1.0.0" Packages.TrustedManagedRbo [||] [| "app.rbo" |] with
                    | Packages.Ok stage ->
                        match Packages.addAsset stage "app.rbo" rboBytes with
                        | Packages.Ok () ->
                            match Packages.commitStage stage with
                            | Packages.Ok pkgRef ->
                                match Packages.bindProfile store "pkg-notes" [| pkgRef |] with
                                | Packages.Ok _ ->
                                    let prefix =
                                        if pkgRef.DigestHex.Length > 12 then pkgRef.DigestHex.Substring(0, 12)
                                        else pkgRef.DigestHex
                                    putS "[PACKAGES] committed pkg-notes@1.0.0 sha256="
                                    putS prefix
                                    putS " (TrustedManagedRbo)\n"
                                | Packages.Err _ -> putS "[PACKAGES] WARN bindProfile failed\n"
                            | Packages.Err _ -> putS "[PACKAGES] WARN commitStage failed\n"
                        | Packages.Err _ -> putS "[PACKAGES] WARN addAsset failed\n"
                    | Packages.Err _ -> putS "[PACKAGES] WARN beginStage failed\n"
                | None -> ()
            Some store
        | Packages.Err _ ->
            putS "[PACKAGES] WARN Packages/1 init failed\n"
            None

    let appReg = AppRunner.createRegistry ()
    let pwaHost : AppRunner.IPwaHost<GpuPort, ProcIdentity> =
        BrowserApp.createPwaHost st.Gate st.WallClock st.NetFactory st.BrowserCa st.FontPack st.VmImage

    let profileSlots = ResizeArray<ProfileSlot>()
    for i = 0 to allProfiles.Length - 1 do
        profileSlots.Add
            { Id = allProfiles.[i].Id
              Provisioned = false
              Generation = 0
              ExtraCount = 0
              VolumeName = ""
              DirGrant = None }

    let registerPwa (appId: string) (name: string) (startUrl: string) (origin: string) : bool =
        match AppRunner.getApp appReg appId with
        | Some existing -> existing.Runner = AppRunner.Pwa
        | None ->
            let manifest : AppRunner.AppManifest =
                { AppId = appId
                  Name = name
                  Runner = AppRunner.Pwa
                  ArtifactRef = startUrl
                  DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
                  OriginAllowlist = [| origin |]
                  MinimalChrome = true }
            match AppRunner.registerApp appReg manifest with
            | AppRunner.Err e ->
                putS "[APP-MGR] WARN PWA register failed: "; putS e; nl ()
                false
            | AppRunner.Ok _ ->
                match AppRunner.createProfile appReg appId "default" "Default" with
                | AppRunner.Err e ->
                    putS "[APP-MGR] WARN PWA default profile failed: "; putS e; nl ()
                    false
                | AppRunner.Ok spec ->
                    profileSlots.Add
                        { Id = appId
                          Provisioned = false
                          Generation = 0
                          ExtraCount = 0
                          VolumeName = ""
                          DirGrant = None }
                    AppManager.addCatalogItem srv
                        { Id = appId
                          Label = name
                          Badge = "PWA"
                          DefaultW = 820
                          DefaultH = 600 }
                    putS "[APP-MGR] installed PWA "; putS appId
                    putS " name=\""; putS name
                    putS "\" url="; putS startUrl
                    putS " origin="; putS origin
                    putS " storage="; putS spec.VfsRootPath; putS "/pwa-storage\n"
                    true

    let mutable browserLaunched = false

    let ensureDefaultProvisioned (profileId: string) =
        match findSlot profileSlots profileId with
        | Some slot ->
            if not slot.Provisioned then
                slot.Provisioned <- true
                if slot.Generation < 1 then slot.Generation <- 1
                let volName = profileId + "/gen" + string slot.Generation
                match blockPoolOpt with
                | Some cat ->
                    match BlockPool.provisionVolume cat volName 4 16 with
                    | BlockPool.Ok _ -> slot.VolumeName <- volName
                    | BlockPool.Err _ -> ()
                | None -> ()
                match vfsRootOpt with
                | Some root ->
                    let appDir = "profiles/" + profileId
                    let genDir = appDir + "/gen" + string slot.Generation
                    VfsScope.mkdir root appDir |> ignore
                    VfsScope.mkdir root genDir |> ignore
                    match VfsScope.narrow root (int64 slot.Generation + 10L) genDir VfsScope.ReadWrite (64L * 1024L) 32 with
                    | VfsScope.Ok g ->
                        ProfileServices.writeConfigKv g profileId slot.Generation 0 |> ignore
                        slot.DirGrant <- Some g
                    | VfsScope.Err _ -> ()
                | None -> ()
                putS "[APP-MGR] provisioned default profile "
                putS profileId
                putS " gen="
                putd slot.Generation
                putS " vol="
                putS volName
                putS " blocks=4\n"
        | None -> ()

    let launchProfile (profileId: string) (handedPort: GpuPort) (w: int) (h: int) (argCode: int) : ProcIdentity =
        match profileId with
        | "browser" ->
            ensureDefaultProvisioned profileId
            let navRing = if not browserLaunched then st.BrowserNavRing else 0
            browserLaunched <- true
            let pwaInstaller = AppManager.mintPwaInstaller srv
            let installerOpt = if AppManager.clientAvailable pwaInstaller then Some pwaInstaller else None
            BrowserApp.startVmLiveSized st.Gate st.WallClock handedPort st.NetFactory st.BrowserCa st.FontPack st.VmImage st.InitialUrl w h navRing installerOpt
        | "containers" ->
            ensureDefaultProvisioned profileId
            let pClient = AppManager.mintClient srv isBrowserOnly
            let cEnv: DinahWispApp.Env =
                { NetFactory = Some st.NetFactory
                  ContainersCfg = st.ContainersCfg
                  AppMgr = pClient
                  FontsBuf = st.FontPack }
            DinahWispApp.start handedPort w h cEnv
        | "dinah-repl" ->
            ensureDefaultProvisioned profileId
            let pClient = AppManager.mintClient srv AppManager.allowAll
            let rEnv: DinahReplApp.Env =
                { NetFactory = Some st.NetFactory
                  ContainersCfg = st.ContainersCfg
                  SshHost = st.SshCfg.Host
                  SshPort = st.SshCfg.Port
                  SshUser = st.SshCfg.User
                  SshPass = ""
                  AppMgr = pClient
                  MonoBuf = st.FontPack
                  Logs = Some DinahReplApp.readOnlyLogs
                  InitialCommands = [| "vars"; "ctrs.ps()"; "sshfs.ls(\"/\")" |] }
            DinahReplApp.start handedPort w h rEnv
        | "ssh-term" ->
            ensureDefaultProvisioned profileId
            let monoBuf =
                if st.FontPack = noFrozenBuf then noFrozenBuf
                else
                    match Fonts.openCatalog st.FontPack with
                    | Some cat -> SshTermApp.selectMonoFont (Fonts.grant cat (Fonts.filterByGenerics [Fonts.Monospace]))
                    | None -> noFrozenBuf
            let netOpt =
                if st.SshCfg.Host = "loopback" || st.SshCfg.Host = "demo" then None
                else Some st.NetFactory
            let pid = SshTermApp.startSized handedPort netOpt monoBuf st.SshCfg w h
            if monoBuf <> noFrozenBuf then bufFrozenRelease monoBuf
            pid
        | "network" ->
            ensureDefaultProvisioned profileId
            let logs = AppManager.mintClient srv (fun p -> p.Id = "logs")
            NetworkApp.start handedPort st.FontPack w h logs
        | "logs" ->
            let filter =
                if argCode = NetworkApp.WifiLogArg then "Wi-Fi"
                elif argCode = CrashLogArg then "Crash"
                else "All"
            LogsApp.start handedPort w h st.FontPack filter
        | "app-store" ->
            ensureDefaultProvisioned profileId
            let rpcClient = LinuxCompartments.mintRpcClient linuxRpc
            let pClient = AppManager.mintClient srv AppManager.allowAll
            let sEnv: AppStoreApp.Env =
                { RpcClient = if LinuxCompartments.rpcClientAvailable rpcClient then Some rpcClient.Channel else None
                  InstallRing = if coKernelHookOpt.IsSome then installRing else 0
                  AppMgr = pClient
                  FontsBuf = st.FontPack }
            AppStoreApp.start handedPort w h sEnv
        | "linux-mgr" ->
            ensureDefaultProvisioned profileId
            let rpcClient = LinuxCompartments.mintRpcClient linuxRpc
            let lEnv: LinuxManagerApp.Env =
                { DispatchAction = logLinuxAction
                  RpcClient = if LinuxCompartments.rpcClientAvailable rpcClient then Some rpcClient.Channel else None
                  FontsBuf = st.FontPack }
            LinuxManagerApp.start handedPort w h lEnv
        | "mobile-home" ->
            ensureDefaultProvisioned profileId
            let pClient = AppManager.mintClient srv AppManager.allowAll
            let mEnv: MobileHome.Env =
                { ClockOffsetMs = st.WallClock
                  FontPack = st.FontPack
                  AppMgr = pClient }
            MobileHome.start handedPort mEnv
        | "pkg-notes" ->
            ensureDefaultProvisioned profileId
            match pkgStoreOpt with
            | None ->
                putS "[PKG-APP] FAIL no Packages/1 store\n"
                gpuClosePort handedPort
                0L<procidentity>
            | Some store ->
                match Packages.delegateClosure store "pkg-notes" with
                | Packages.Err _ ->
                    putS "[PKG-APP] FAIL no pkg-notes package committed\n"
                    gpuClosePort handedPort
                    0L<procidentity>
                | Packages.Ok closure ->
                    match Packages.resolve closure "pkg-notes" with
                    | Packages.Err _ ->
                        putS "[PKG-APP] FAIL resolve pkg-notes\n"
                        gpuClosePort handedPort
                        0L<procidentity>
                    | Packages.Ok view ->
                        match Packages.requireTrustedRboHandle st.RboMinter view "app.rbo" with
                        | Packages.Err _ ->
                            putS "[PKG-APP] FAIL untrusted or missing app.rbo\n"
                            gpuClosePort handedPort
                            0L<procidentity>
                        | Packages.Ok rbo ->
                            let imgOpt = PkgAppHost.loadTrusted rbo
                            rboRelease rbo
                            match imgOpt with
                            | None ->
                                putS "[PKG-APP] FAIL RBP1 link rejected\n"
                                gpuClosePort handedPort
                                0L<procidentity>
                            | Some img ->
                                let slotOpt = findSlot profileSlots profileId
                                let gen = match slotOpt with Some s -> s.Generation | None -> 1
                                let dirOpt = match slotOpt with Some s -> s.DirGrant | None -> None
                                let blkOpt =
                                    match slotOpt, blockPoolOpt with
                                    | Some s, Some cat when s.VolumeName.Length > 0 ->
                                        match BlockPool.openOwner cat s.VolumeName with
                                        | BlockPool.Ok owner ->
                                            match BlockLease.delegateSession owner true with
                                            | BlockLease.Ok sess -> Some sess
                                            | BlockLease.Err _ -> None
                                        | BlockPool.Err _ -> None
                                    | _ -> None
                                let digestPrefix =
                                    match Packages.manifest view with
                                    | Packages.Ok m ->
                                        let d = m.Ref.DigestHex
                                        if d.Length > 12 then d.Substring(0, 12) else d
                                    | Packages.Err _ -> "unknown"
                                let storeClient = ProfileServices.mintClient profileSvc profileId gen blkOpt dirOpt
                                PkgAppHost.start handedPort w h img digestPrefix storeClient
        | "dotnet-app" ->
            if st.DotnetAppElf = noFrozenBuf then
                putS "[DOTNET-APP] FAIL no opt/fsc/dotnet-app ELF\n"
                gpuClosePort handedPort
                0L<procidentity>
            else
                let decodeUtf8Slice (buf: byte[]) (offset: int) (len: int) : string =
                    if len <= 0 || offset < 0 || offset + len > buf.Length then ""
                    else
                        let pages = (len + 4095) / 4096
                        let tmp = pageAllocContiguousK pages
                        if kIsNull tmp then ""
                        else
                            for i = 0 to len - 1 do
                                kWr8 tmp (i * 1<bytes>) (int buf.[offset + i])
                            let s = strFromBytes tmp (len * 1<bytes>)
                            pageFreeContiguousK tmp (pages * 1<pages>)
                            s
                let encodeStrUtf8 (s: string) : byte[] =
                    let n = int (strByteLen s)
                    if n <= 0 then [||]
                    else
                        let out = Array.zeroCreate<byte> n
                        for i = 0 to n - 1 do
                            out.[i] <- byte (strByteAt s i)
                        out
                let wrU32LE (buf: byte[]) (off: int) (v: uint32) =
                    buf.[off] <- byte (v &&& 0xFFu)
                    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
                    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
                    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)
                let wrI64LE (buf: byte[]) (off: int) (v: int64) =
                    let uv = uint64 v
                    for i = 0 to 7 do
                        buf.[off + i] <- byte ((uv >>> (i * 8)) &&& 0xFFUL)
                let rdU32LE (buf: byte[]) (off: int) : uint32 =
                    uint32 buf.[off]
                    ||| (uint32 buf.[off + 1] <<< 8)
                    ||| (uint32 buf.[off + 2] <<< 16)
                    ||| (uint32 buf.[off + 3] <<< 24)
                let rdI64LE (buf: byte[]) (off: int) : int64 =
                    let mutable uv = 0UL
                    for i = 0 to 7 do
                        uv <- uv ||| (uint64 buf.[off + i] <<< (i * 8))
                    int64 uv
                let packRpcReply (reqId: uint32) (resKind: uint32) (resWord: int64) (payload: byte[]) : byte[] =
                    let plen = payload.Length
                    let out = Array.zeroCreate<byte> (20 + plen)
                    wrU32LE out 0 reqId
                    wrU32LE out 4 resKind
                    wrI64LE out 8 resWord
                    wrU32LE out 16 (uint32 plen)
                    for i = 0 to plen - 1 do
                        out.[20 + i] <- payload.[i]
                    out
                let formatAppList (client: AppManager.Client) : string =
                    let items = AppManager.list client
                    let mutable s = ""
                    for i = 0 to items.Length - 1 do
                        if i > 0 then s <- s + "\n"
                        let it = items.[i]
                        s <- s + it.Id + "\t" + it.Label + "\t" + it.Badge + "\t" + string it.DefaultW + "x" + string it.DefaultH
                    s
                let linuxClient = LinuxCompartments.mintRpcClient linuxRpc
                let appClient = AppManager.mintClient srv AppManager.allowAll
                let dnWorker (gate: Ring3Gate, elf: FrozenBuf, pkg: FrozenBuf, fontPack: FrozenBuf, wallClock: int64, appsCli: AppManager.Client, linuxCli: LinuxCompartments.RpcClient, gpuPort: GpuPort, ww: int, hh: int) =
                    bufCapStrict ()
                    bufFrozenTake elf |> ignore
                    if pkg <> noFrozenBuf then bufFrozenTake pkg |> ignore
                    if fontPack <> noFrozenBuf then bufFrozenTake fontPack |> ignore
                    let elfOpt = bufFrozenBytes elf (bufFrozenLength elf)
                    bufFrozenRelease elf
                    let pkgOpt =
                        if pkg <> noFrozenBuf then
                            let b = bufFrozenBytes pkg (bufFrozenLength pkg)
                            bufFrozenRelease pkg
                            b
                        else None
                    let (diskReg, cleanupDisks) = openDesktopDiskAdmin ()
                    let cleanupCaps () =
                        cleanupDisks ()
                        AppManager.closeClient appsCli
                        LinuxCompartments.closeRpcClient linuxCli
                        if fontPack <> noFrozenBuf then bufFrozenRelease fontPack
                    match elfOpt with
                    | None ->
                        putS "[DOTNET-APP] FAIL copy ELF\n"
                        cleanupCaps ()
                        gpuClosePort gpuPort
                    | Some elfBytes ->
                        match RawSurface.openClient gpuPort ww hh with
                        | None ->
                            putS "[DOTNET-APP] FAIL openClient\n"
                            cleanupCaps ()
                        | Some surface ->
                            match PalProbe.openSurfaceWorker gate elfBytes pkgOpt ww hh 1048576 with
                            | Error e ->
                                putS "[DOTNET-APP] FAIL openSurfaceWorker: "; putS e; nl ()
                                cleanupCaps ()
                                RawSurface.retire surface
                            | Ok sess ->
                                let appsSvc =
                                    CapRpc.service "AppManager/1" [|
                                        CapRpc.methodOf 2 "list" CapRpc.emptyKind CapRpc.textKind (fun _ ->
                                            CapRpc.Text (formatAppList appsCli))
                                        CapRpc.methodOf 3 "count" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
                                            CapRpc.Word (int64 (AppManager.list appsCli).Length))
                                        CapRpc.methodOf 4 "activate" CapRpc.textKind CapRpc.textKind (fun arg ->
                                            match arg with
                                            | CapRpc.Text profileId ->
                                                if AppManager.activate appsCli profileId 0 then
                                                    CapRpc.Text ("activated:" + profileId)
                                                else
                                                    CapRpc.Error CapRpc.unknown
                                            | _ -> CapRpc.Error CapRpc.badType)
                                    |]
                                let clockSvc =
                                    CapRpc.service "Clock/1" [|
                                        CapRpc.methodOf 2 "uptimeMs" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
                                            CapRpc.Word (int64 (nowMs ())))
                                        CapRpc.methodOf 3 "wallMs" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
                                            CapRpc.Word (wallClock + int64 (nowMs ())))
                                    |]
                                let fontsSvc =
                                    if fontPack <> noFrozenBuf then
                                        match Fonts.openCatalog fontPack with
                                        | Some cat -> Fonts.capRpcService (Fonts.grant cat Fonts.allowAll)
                                        | None -> CapRpc.service "Fonts/1" [||]
                                    else
                                        CapRpc.service "Fonts/1" [||]
                                let hasLinux = LinuxCompartments.rpcClientAvailable linuxCli
                                let linuxSvc =
                                    if hasLinux then CapRpc.root linuxCli.Channel
                                    else CapRpc.service "LinuxRun/1" [||]
                                let svcNames = [| "apps"; "clock"; "fonts"; "linux"; "disk_admin" |]
                                putS "[DISK-ADMIN] DiskAdmin/1 registered disks="
                                putd diskReg.Disks.Count
                                nl ()
                                let rootEnv =
                                    CapRpc.environment svcNames (fun name ->
                                        match name with
                                        | "apps" -> appsSvc
                                        | "clock" -> clockSvc
                                        | "fonts" -> fontsSvc
                                        | "linux" -> linuxSvc
                                        | "disk_admin" -> DiskAdmin.capRpcServiceForOwner 0L (DiskAdmin.createSession diskReg)
                                        | _ -> CapRpc.Error CapRpc.unknown)
                                let rpcTable = ResizeArray<CapRpc.Value>()
                                rpcTable.Add rootEnv
                                let resolvedNames = ResizeArray<string>()
                                let resolvedHandles = ResizeArray<int>()
                                let findResolved (name: string) : int =
                                    let mutable found = -1
                                    let mutable i = 0
                                    while found < 0 && i < resolvedNames.Count do
                                        if resolvedNames.[i] = name then found <- resolvedHandles.[i]
                                        i <- i + 1
                                    found
                                let isCachedHandle (h: int) : bool =
                                    let mutable found = false
                                    let mutable i = 0
                                    while not found && i < resolvedHandles.Count do
                                        if resolvedHandles.[i] = h then found <- true
                                        i <- i + 1
                                    found
                                let rpcFree = ResizeArray<int>()
                                let allocRpcSlot (v: CapRpc.Value) : int =
                                    if rpcFree.Count > 0 then
                                        let last = rpcFree.Count - 1
                                        let slot = rpcFree.[last]
                                        rpcFree.RemoveAt last
                                        rpcTable.[slot] <- v
                                        slot
                                    else
                                        let slot = rpcTable.Count
                                        rpcTable.Add v
                                        slot
                                let handleCapRpcReq (payload: byte[]) =
                                    if payload.Length >= 24 then
                                        let reqId = rdU32LE payload 0
                                        let handle = int (rdU32LE payload 4)
                                        let methodId = int (rdU32LE payload 8)
                                        let argKind = rdU32LE payload 12
                                        let argWord = rdI64LE payload 16
                                        let reply =
                                            if handle < 0 || handle >= rpcTable.Count then
                                                packRpcReply reqId 6u (int64 CapRpc.unknown) [||]
                                            elif methodId = 1 then
                                                // Explicit drop: invoke serviceWithDrop (e.g. DiskAdmin/1 session revocation)
                                                // and free non-root, non-cached slots for reuse.
                                                if handle > 0 && not (isCachedHandle handle) then
                                                    match rpcTable.[handle] with
                                                    | CapRpc.Empty -> ()
                                                    | capVal ->
                                                        CapRpc.invoke capVal 1 CapRpc.Empty |> ignore
                                                        rpcTable.[handle] <- CapRpc.Empty
                                                        rpcFree.Add handle
                                                packRpcReply reqId 0u 0L [||]
                                            else
                                                let extraLen = payload.Length - 24
                                                let argOpt =
                                                    if argKind = 0u then Some CapRpc.Empty
                                                    elif argKind = 1u then Some (CapRpc.Word argWord)
                                                    elif argKind = 2u then Some (CapRpc.Text (decodeUtf8Slice payload 24 extraLen))
                                                    elif argKind = 3u then
                                                        let h = bufAllocPrivate (extraLen * 1<bytes>)
                                                        if h = 0 then None
                                                        else
                                                            let mutable pos = 0
                                                            while pos < extraLen do
                                                                let chunk = min (extraLen - pos) (bufSpan h pos)
                                                                let p = bufAtPtr h pos chunk
                                                                for i = 0 to chunk - 1 do
                                                                    kWr8 p (i * 1<bytes>) (int payload.[24 + pos + i])
                                                                pos <- pos + chunk
                                                            bufSetLen h extraLen
                                                            let fb = bufFreeze h
                                                            if fb = noFrozenBuf then
                                                                bufRelease h
                                                                None
                                                            else
                                                                Some (CapRpc.Bytes fb)
                                                    elif argKind = uint32 CapRpc.boolKind then
                                                        Some (CapRpc.Bool (argWord <> 0L))
                                                    elif argKind = uint32 CapRpc.tupleKind || argKind = uint32 CapRpc.listKind || argKind = uint32 CapRpc.recordKind then
                                                        let slice = Array.zeroCreate<byte> extraLen
                                                        if extraLen > 0 then Array.blit payload 24 slice 0 extraLen
                                                        match CapRpc.decodeRVal1 slice with
                                                        | Ok rv ->
                                                            Some (CapRpc.rvalToValue rv (fun h ->
                                                                let idx = int h
                                                                if idx >= 0 && idx < rpcTable.Count then rpcTable.[idx]
                                                                else CapRpc.Error CapRpc.unknown))
                                                        | Error _ -> None
                                                    else None
                                                match argOpt with
                                                | None -> packRpcReply reqId 6u (int64 CapRpc.badType) [||]
                                                | Some arg ->
                                                    let cachedHandle =
                                                        if handle = 0 && methodId = 3 then
                                                            match arg with
                                                            | CapRpc.Text n -> findResolved n
                                                            | _ -> -1
                                                        else -1
                                                    if cachedHandle >= 0 then
                                                        packRpcReply reqId 4u (int64 cachedHandle) [||]
                                                    else
                                                        let res = CapRpc.invoke rpcTable.[handle] methodId arg
                                                        let rec releaseArgBufs (v: CapRpc.Value) =
                                                            match v with
                                                            | CapRpc.Bytes fb -> bufFrozenRelease fb
                                                            | CapRpc.Tuple items | CapRpc.List items ->
                                                                for i = 0 to items.Length - 1 do releaseArgBufs items.[i]
                                                            | CapRpc.Record fields ->
                                                                for i = 0 to fields.Length - 1 do releaseArgBufs (snd fields.[i])
                                                            | _ -> ()
                                                        releaseArgBufs arg
                                                        match res with
                                                        | CapRpc.Empty -> packRpcReply reqId 0u 0L [||]
                                                        | CapRpc.Word w -> packRpcReply reqId 1u w [||]
                                                        | CapRpc.Text s -> packRpcReply reqId 2u 0L (encodeStrUtf8 s)
                                                        | CapRpc.Bytes fb ->
                                                            let blen = bufFrozenLength fb
                                                            let data =
                                                                if blen <= 0 then [||]
                                                                else
                                                                    match bufFrozenBytes fb blen with
                                                                    | Some b -> b
                                                                    | None -> [||]
                                                            bufFrozenRelease fb
                                                            packRpcReply reqId 3u 0L data
                                                        | CapRpc.Bool b -> packRpcReply reqId (uint32 CapRpc.boolKind) (if b then 1L else 0L) [||]
                                                        | CapRpc.Tuple _ | CapRpc.List _ | CapRpc.Record _ as rich ->
                                                            let exportObj (v: CapRpc.Value) : int64 =
                                                                int64 (allocRpcSlot v)
                                                            let rv = CapRpc.valueToRVal rich exportObj
                                                            match CapRpc.encodeRVal1 rv with
                                                            | Ok encoded -> packRpcReply reqId (uint32 (CapRpc.kind rich)) 0L encoded
                                                            | Error _ -> packRpcReply reqId 6u (int64 CapRpc.exhausted) [||]
                                                        | CapRpc.Capability _ | CapRpc.Remote _ as objVal ->
                                                            let newH = allocRpcSlot objVal
                                                            if handle = 0 && methodId = 3 then
                                                                match arg with
                                                                | CapRpc.Text n when n <> "disk_admin" ->
                                                                    resolvedNames.Add n
                                                                    resolvedHandles.Add newH
                                                                | _ -> ()
                                                            packRpcReply reqId 4u (int64 newH) [||]
                                                        | CapRpc.Description sigInfo ->
                                                            let packed = int64 (sigInfo.Id ||| (sigInfo.Input <<< 16) ||| (sigInfo.Output <<< 24))
                                                            packRpcReply reqId 5u packed (encodeStrUtf8 sigInfo.Name)
                                                        | CapRpc.Error code -> packRpcReply reqId 6u (int64 code) [||]
                                                        | _ -> packRpcReply reqId 6u (int64 CapRpc.badType) [||]
                                        OsChan.sendFramed sess.Channel 21u reply |> ignore
                                putS "[DOTNET-APP] ready "; putd ww; putS "x"; putd hh; putS " caprpc=5\n"
                                let mutable running = true
                                let inputMsg = Array.zeroCreate<byte> 8
                                let mutable guestDue = deadlineInUs 0L<us>
                                // Each grant is a complete snapshot. Accumulate repairs
                                // even for slots held by the compositor or staged locally.
                                let repairs = Array.create RawSurface.slotCount (struct (0, 0, ww, hh))
                                while running do
                                    let ev = RawSurface.pollUntil surface guestDue
                                    match ev.Scalar with
                                    | -1 | 0x06000000 ->
                                        inputMsg.[0] <- byte (ev.Scalar &&& 0xFF)
                                        inputMsg.[1] <- byte ((ev.Scalar >>> 8) &&& 0xFF)
                                        inputMsg.[2] <- byte ((ev.Scalar >>> 16) &&& 0xFF)
                                        inputMsg.[3] <- byte ((ev.Scalar >>> 24) &&& 0xFF)
                                        inputMsg.[4] <- 0uy; inputMsg.[5] <- 0uy; inputMsg.[6] <- 0uy; inputMsg.[7] <- 0uy
                                        OsChan.sendFramed sess.Channel 10u inputMsg |> ignore
                                        running <- false
                                    | 0 -> ()
                                    | s ->
                                        inputMsg.[0] <- byte (s &&& 0xFF)
                                        inputMsg.[1] <- byte ((s >>> 8) &&& 0xFF)
                                        inputMsg.[2] <- byte ((s >>> 16) &&& 0xFF)
                                        inputMsg.[3] <- byte ((s >>> 24) &&& 0xFF)
                                        inputMsg.[4] <- byte (ev.Mods &&& 0xFF)
                                        inputMsg.[5] <- byte ((ev.Mods >>> 8) &&& 0xFF)
                                        inputMsg.[6] <- byte ((ev.Mods >>> 16) &&& 0xFF)
                                        inputMsg.[7] <- byte ((ev.Mods >>> 24) &&& 0xFF)
                                        OsChan.sendFramed sess.Channel 10u inputMsg |> ignore
                                    if running then
                                        match sess.PumpSlice 8192 with
                                        | Ok (Some due) ->
                                            guestDue <- due
                                            let mutable drained = 0
                                            let mutable left = ww
                                            let mutable top = hh
                                            let mutable right = 0
                                            let mutable bottom = 0
                                            while drained < 16 do
                                                match OsChan.tryRecvFramed sess.Channel with
                                                | Ok (Some (kind, payload)) when kind = 1u && payload.Length >= 16 ->
                                                    let rx = int payload.[0] ||| (int payload.[1] <<< 8) ||| (int payload.[2] <<< 16) ||| (int payload.[3] <<< 24)
                                                    let ry = int payload.[4] ||| (int payload.[5] <<< 8) ||| (int payload.[6] <<< 16) ||| (int payload.[7] <<< 24)
                                                    let rw = int payload.[8] ||| (int payload.[9] <<< 8) ||| (int payload.[10] <<< 16) ||| (int payload.[11] <<< 24)
                                                    let rh = int payload.[12] ||| (int payload.[13] <<< 8) ||| (int payload.[14] <<< 16) ||| (int payload.[15] <<< 24)
                                                    if rx = 0 && ry = 0 && rw = 0 && rh = 0 then
                                                        left <- 0
                                                        top <- 0
                                                        right <- ww
                                                        bottom <- hh
                                                    elif rx >= 0 && ry >= 0 && rw > 0 && rh > 0 && rw <= ww - rx && rh <= hh - ry then
                                                        left <- min left rx
                                                        top <- min top ry
                                                        right <- max right (rx + rw)
                                                        bottom <- max bottom (ry + rh)
                                                | Ok (Some (kind, payload)) when kind = 20u ->
                                                    handleCapRpcReq payload
                                                | Ok (Some _) -> ()
                                                | _ -> drained <- 16
                                                drained <- drained + 1
                                            if right > left && bottom > top then
                                                for i = 0 to repairs.Length - 1 do
                                                    let struct (x0, y0, x1, y1) = repairs.[i]
                                                    repairs.[i] <- struct (min x0 left, min y0 top, max x1 right, max y1 bottom)
                                                let damage = struct (left, top, right - left, bottom - top)
                                                running <- RawSurface.presentDamageWith surface damage (fun slot buf _len ->
                                                    let struct (x0, y0, x1, y1) = repairs.[slot]
                                                    let copied = sess.CopySurfaceRect buf x0 y0 (x1 - x0) (y1 - y0)
                                                    if copied then repairs.[slot] <- struct (ww, hh, 0, 0)
                                                    copied)
                                        | Ok None -> running <- false
                                        | Error e ->
                                            putS "[DOTNET-APP] FAULT: "; putS e; nl ()
                                            running <- false
                                sess.Close ()
                                cleanupCaps ()
                                RawSurface.retire surface
                                putS "[DOTNET-APP] closed\n"
                let dnAbort child =
                    gpuClosePort handedPort
                    if st.DotnetAppElf <> noFrozenBuf then bufFrozenReclaim st.DotnetAppElf child
                    if st.DotnetAppPkg <> noFrozenBuf then bufFrozenReclaim st.DotnetAppPkg child
                    if st.FontPack <> noFrozenBuf then bufFrozenReclaim st.FontPack child
                    AppManager.closeClient appClient
                    LinuxCompartments.closeRpcClient linuxClient
                    endpointAbort child
                spawnWithWiring "dotnet-app" 0 (heapSize 805306368L<bytes>) 524288L<bytes>
                    (fun child ->
                        let mp = gpuMovePort handedPort child
                        let elfOk = bufFrozenShare st.DotnetAppElf child
                        let pkgOk = st.DotnetAppPkg = noFrozenBuf || bufFrozenShare st.DotnetAppPkg child
                        let fontOk = st.FontPack = noFrozenBuf || bufFrozenShare st.FontPack child
                        let movedApps =
                            if AppManager.clientAvailable appClient then AppManager.moveClient appClient child
                            else AppManager.emptyClient
                        let movedLinux =
                            if LinuxCompartments.rpcClientAvailable linuxClient then LinuxCompartments.moveRpcClient linuxClient child
                            else LinuxCompartments.emptyRpcClient
                        if not (gpuPortAvailable mp && elfOk && pkgOk && fontOk) then
                            if elfOk then bufFrozenReclaim st.DotnetAppElf child
                            if pkgOk && st.DotnetAppPkg <> noFrozenBuf then bufFrozenReclaim st.DotnetAppPkg child
                            if fontOk && st.FontPack <> noFrozenBuf then bufFrozenReclaim st.FontPack child
                            AppManager.closeClient movedApps
                            LinuxCompartments.closeRpcClient movedLinux
                            None
                        else Some (st.Gate, st.DotnetAppElf, st.DotnetAppPkg, st.FontPack, st.WallClock, movedApps, movedLinux, mp, w, h))
                    dnWorker dnAbort
        | _ ->
            match AppRunner.getApp appReg profileId with
            | Some app when app.Runner = AppRunner.Pwa ->
                ensureDefaultProvisioned profileId
                match AppRunner.resolveLaunch appReg profileId "default" w h with
                | AppRunner.Err e ->
                    putS "[APP-MGR] FAIL PWA resolveLaunch "; putS profileId; putS ": "; putS e; nl ()
                    gpuClosePort handedPort
                    0L<procidentity>
                | AppRunner.Ok plan ->
                    match AppRunner.launchPwaViaHost pwaHost app plan handedPort w h with
                    | AppRunner.Ok pid ->
                        match plan with
                        | AppRunner.PwaLaunch (_, allowed, storageRoot, _, pwaPid, gen) ->
                            putS "[APP-MGR] launched PWA "; putS app.AppId
                            putS " host="; putS pwaHost.HostId
                            putS " profile="; putS pwaPid
                            putS " gen="; putd gen
                            putS " storage="; putS storageRoot
                            putS " origins="; putd allowed.Length; nl ()
                        | _ -> ()
                        pid
                    | AppRunner.Err e ->
                        putS "[APP-MGR] FAIL PWA launchViaHost "; putS profileId; putS ": "; putS e; nl ()
                        gpuClosePort handedPort
                        0L<procidentity>
            | _ ->
                gpuClosePort handedPort
                0L<procidentity>

    let activateProfile (profileId: string) (argCode: int) : bool =
        if profileId = "browser" && st.BrowserNavRing <> 0 then
            ringTryWriteWake st.BrowserNavRing argCode = 1
        elif st.PendingLaunchRing <> 0 then
            let idx = findAllProfileIndex profileId
            if idx >= 0 then
                putS "[APP-MGR] queued launch "; putS profileId; nl ()
                ringTryWriteWake st.PendingLaunchRing ((idx <<< 16) ||| (argCode &&& 0xFFFF)) = 1
            else false
        else false

    let resetProfile (profileId: string) : bool =
        match findSlot profileSlots profileId with
        | Some slot ->
            ProfileServices.revokeForProfile profileSvc profileId
            match slot.DirGrant with
            | Some g -> VfsScope.revoke g
            | None -> ()
            slot.DirGrant <- None
            if slot.VolumeName.Length > 0 then
                match blockPoolOpt with
                | Some cat -> BlockPool.uninstallVolume cat slot.VolumeName |> ignore
                | None -> ()
            slot.VolumeName <- ""
            slot.Generation <- slot.Generation + 1
            slot.Provisioned <- false
            match AppRunner.getApp appReg profileId with
            | Some app when app.Runner = AppRunner.Pwa ->
                match AppRunner.resetProfile appReg profileId "default" with
                | AppRunner.Ok updated ->
                    putS "[APP-MGR] reset PWA "; putS profileId
                    putS " gen="; putd updated.Generation
                    putS " storage="; putS updated.VfsRootPath; putS "/pwa-storage"
                    putS " wipes="; putd (AppRunner.getWipeCount appReg)
                    putS " net="; putS updated.NetPolicy; nl ()
                | AppRunner.Err e ->
                    putS "[APP-MGR] WARN PWA reset failed: "; putS e; nl ()
            | _ -> ()
            putS "[APP-MGR] reset profile "
            putS profileId
            putS " gen="
            putd slot.Generation
            putS " (blocks zeroed)\n"
            true
        | None -> false

    let createProfile (appId: string) : int =
        match findSlot profileSlots appId with
        | Some slot ->
            slot.ExtraCount <- slot.ExtraCount + 1
            let volName = appId + "/extra-" + string slot.ExtraCount
            match blockPoolOpt with
            | Some cat -> BlockPool.provisionVolume cat volName 4 16 |> ignore
            | None -> ()
            match AppRunner.getApp appReg appId with
            | Some app when app.Runner = AppRunner.Pwa ->
                let extraProfileId = "extra-" + string slot.ExtraCount
                let extraDisplay = "Profile " + string slot.ExtraCount
                match AppRunner.createProfile appReg appId extraProfileId extraDisplay with
                | AppRunner.Ok spec ->
                    putS "[APP-MGR] created PWA profile "; putS appId
                    putS "/"; putS extraProfileId
                    putS " gen="; putd spec.Generation
                    putS " storage="; putS spec.VfsRootPath; putS "/pwa-storage\n"
                | AppRunner.Err e ->
                    putS "[APP-MGR] WARN PWA createProfile failed: "; putS e; nl ()
            | _ -> ()
            putS "[APP-MGR] created extra profile "
            putS appId
            putS " #"
            putd slot.ExtraCount
            putS " vol="
            putS volName
            putS " blocks=4\n"
            slot.ExtraCount
        | None -> 0

    let handlers: AppManager.ServeHandlers =
        { OnLaunch = launchProfile
          OnActivate = activateProfile
          OnReset = resetProfile
          OnCreate = createProfile
          OnRegisterPwa = registerPwa
          AddServices = fun events ->
              if not (kIsNull svcScratch) then ProfileServices.addRequests profileSvc svcScratch events
              LinuxCompartments.addRpcRequests linuxRpc events }

    putS "[APP-MGR] provider ready (AppManager/1)\n"
    AppManager.serveLoop srv handlers

    LinuxCompartments.closeRpcServer linuxRpc
    if installRing <> 0 then
        hvCoKernelInstallSubscribe (hvCoKernelBridgeGetActive ()) 0
        ringFree installRing
    ProfileServices.closeAll profileSvc
    if not (kIsNull svcScratch) then pageFreeK svcScratch
    if st.BrowserCa <> noFrozenBuf then bufFrozenRelease st.BrowserCa
    if st.FontPack <> noFrozenBuf then bufFrozenRelease st.FontPack
    if st.VmImage <> noFrozenBuf then bufFrozenRelease st.VmImage
    if st.SeedPackage <> noFrozenBuf then bufFrozenRelease st.SeedPackage
    if st.DotnetAppElf <> noFrozenBuf then bufFrozenRelease st.DotnetAppElf
    if st.DotnetAppPkg <> noFrozenBuf then bufFrozenRelease st.DotnetAppPkg

type private HomeArgs =
    { Display: GpuPort
      Width: int
      Height: int
      ThemeName: string
      WallClock: int64
      RecTrigger: int
      PendingLaunchRing: int
      AutoOpenStore: bool
      FontPack: FrozenBuf
      FontFw: FwPort
      AppMgr: AppManager.Client }

let private waylandWindowProc (gpuPort: GpuPort, id: int64, w: int, h: int) =
    bufCapStrict ()
    match RawSurface.openClient gpuPort w h with
    | None ->
        putS "[WAYLAND-WIN] FAIL openClient\n"
    | Some surface ->
        let mutable last = -1L
        let mutable running = true
        let closed = hvWaylandBridgeClosed id
        let mutable frames = 0
        putS "[WAYLAND-WIN] ready "; putd w; putS "x"; putd h; nl ()
        while running && not (evtReady closed) do
            let epoch = hvWaylandBridgeEpoch ()
            let mutable pressure = Never
            if epoch <> last then
                let buffers = bufGeneration ()
                let messages = msgGeneration ()
                let mutable copied = last
                let submitted = RawSurface.presentWith surface (fun buf _ ->
                    copied <- hvWaylandBridgeBlitToBuf id last buf w h
                    copied <> last)
                if submitted then
                    last <- copied
                    frames <- frames + 1
                    if frames <= 2 then
                        putS "[WAYLAND-WIN] frame seq="; putd (int last); nl ()
                else pressure <- Choose (BuffersChanged buffers, MessagesChanged messages)
            let wake = Choose (closed, Choose (hvWaylandBridgeFrame epoch, pressure))
            syncUntil (Choose (RawSurface.inputReady surface, wake)) deadlineNever |> ignore
            let ev = RawSurface.tryPoll surface
            match ev.Scalar with
            | -1 | 0x06000000 ->
                hvWaylandBridgePushInput id 0x06000000
                running <- false
            | 0 -> ()
            | s -> hvWaylandBridgePushInput id s
        RawSurface.retire surface
        putS "[WAYLAND-WIN] closed\n"

let private desktopRun (args: HomeArgs) =
    bufCapStrict ()
    let inheritedFonts =
        if args.FontPack <> noFrozenBuf && bufFrozenTake args.FontPack then args.FontPack
        else noFrozenBuf
    let fontPack = loadEspFonts "[DESKTOP-HOME]" inheritedFonts args.FontFw
    let uiFonts = loadUiFonts fontPack
    if uiFonts.IsNone then putS "[DESKTOP-HOME] panel fallback=Noto Sans bitmap\n"
    if not (AppManager.watchCatalog args.AppMgr 0) then putS "[DESKTOP-HOME] catalog unavailable\n"
    let mutable items = AppManager.list args.AppMgr
    let mutable menuItems = Array.init items.Length (fun i -> (items.[i].Label, panelBadge items.[i].Id))
    let launchWithArg (idx: int) (argCode: int) : GpuServerPort option =
        if idx < 0 || idx >= items.Length then None
        else
            let info = items.[idx]
            let struct (ox, oy) = windowOrigin info.Id
            let title =
                if info.Id = "logs" && argCode = NetworkApp.WifiLogArg then "Logs - Wi-Fi"
                elif info.Id = "logs" && argCode = CrashLogArg then "Logs - Crash"
                else info.Label
            let struct (clientPort, serverPort) = gpuWirePort true false false title ox oy true
            if not (gpuPortAvailable clientPort) then None
            elif AppManager.queueLaunch args.AppMgr info.Id clientPort info.DefaultW info.DefaultH argCode then
                Some serverPort
            else
                gpuCloseServerPorts [| serverPort |]
                None
    let launchOne idx = launchWithArg idx 0
    let panel = OsPanel.create args.Width args.Height args.WallClock uiFonts args.RecTrigger menuItems
    panel.CrashNotice <- LogReader.bootId LogReader.crash <> 0L
    let wifiRing = WifiMgr.subscribe ()
    let bridgeRing = ringCreate 4
    hvWaylandBridgeWatch bridgeRing
    let catalogChanged n =
        if AppManager.receiveCatalog args.AppMgr n then
            items <- AppManager.list args.AppMgr
            menuItems <- Array.init items.Length (fun i -> (items.[i].Label, panelBadge items.[i].Id))
            OsPanel.setItems panel menuItems
        None
    let requested packed =
        let idx = (packed >>> 16) &&& 0xFFFF
        if idx >= 0 && idx < items.Length then
            putS "[DESKTOP-HOME] dynamic launch "; putS items.[idx].Id; nl ()
            launchWithArg idx (packed &&& 0xFFFF)
        else None
    putS "[PANEL] userland wm2 OS panel enabled\n"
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
              | OsPanel.ViewCrash ->
                  // Always open the crash source, regardless of existing window titles.
                  OverlayFocusOrOpen(
                      "",
                      (fun () -> ()),
                      (fun () ->
                          let res = launchWithArg (findAllProfileIndex "logs") CrashLogArg
                          if res.IsSome then panel.CrashNotice <- false
                          res))
              | OsPanel.OpenNetwork ->
                  let netIdx = findAllProfileIndex "network"
                  if netIdx >= 0 then
                      OverlayFocusOrOpen(
                          "Network",
                          (fun () -> ()),
                          (fun () ->
                              let res = launchOne netIdx
                              if res.IsSome then putS "[PANEL] launch Network\n"
                              res))
                  else OverlayNone
              | OsPanel.LaunchApp idx ->
                  if idx >= 0 && idx < menuItems.Length then
                      let title = fst menuItems.[idx]
                      OverlayFocusOrOpen(
                          title,
                          (fun () ->
                              if idx < items.Length && items.[idx].Id = "browser" then
                                  AppManager.queueActivate args.AppMgr "browser" 1 |> ignore),
                          (fun () ->
                              if idx < items.Length && items.[idx].Id = "browser" then
                                  AppManager.queueActivate args.AppMgr "browser" 1 |> ignore
                                  None
                              else
                                  let res = launchOne idx
                                  if res.IsSome then putS "[PANEL] launch "; putS title; nl ()
                                  res))
                  else OverlayNone
              | OsPanel.ToggleRecord ->
                  if panel.RecTrigger <> 0 && not panel.Recording then
                      if ringTryWriteWake panel.RecTrigger 1 = 1 then
                          OsPanel.setRecording panel true
                          putS "[PANEL] screen recording started\n"
                      else
                          putS "[PANEL] recorder trigger queue full\n"
                  elif panel.Recording then
                      putS "[PANEL] screen recording active\n"
                  else
                      putS "[PANEL] recorder not armed (pass opt/fsc/record-wait=1)\n"
                  OverlayNone
          Dismiss = fun () -> OsPanel.dismiss panel
          Resize = fun w h -> OsPanel.setSize panel w h
          UpdateWindows = fun rawTabs ->
              let tabs = Array.init rawTabs.Length (fun i -> let (sid, title, focused) = rawTabs.[i] in ({ Sid = sid; Title = title; Focused = focused }: OsPanel.WindowTab))
              OsPanel.updateWindows panel tabs
          Tick = fun recording ->
              OsPanel.setRecording panel recording
              OsPanel.tick panel || panel.Dirty
          OnBoot = fun () ->
              let first = launchOne 0
              if args.AutoOpenStore then
                  putS "[DESKTOP-HOME] auto-open app-store\n"
                  [| first; launchOne (findAllProfileIndex "app-store") |]
              else [| first |]
          Wakes =
              [| (endpointRecvEvent args.AppMgr.Resp, catalogChanged)
                 ((if args.PendingLaunchRing = 0 then Never else Recv args.PendingLaunchRing), requested)
                 (WifiMgr.changeEvent wifiRing, fun _ -> None)
                 ((if bridgeRing = 0 then Never else Recv bridgeRing), fun _ ->
                      match hvWaylandBridgeTryPopOpen () with
                      | Some (id, wlW, wlH, wlTitle) ->
                          let maxFitW = min HvVmm.wlBridgeMaxW (max 320 (args.Width - 28))
                          let maxFitH = min HvVmm.wlBridgeMaxH (max 240 (args.Height - 56))
                          let safeW = min (max 64 wlW) maxFitW
                          let safeH = min (max 64 wlH) maxFitH
                          let wx = max 16 (min (args.Width - safeW - 12) ((args.Width - safeW) / 2))
                          let wy = max 12 (min 24 (args.Height - safeH - 44))
                          let struct (clientPort, serverPort) = gpuWirePort true false false wlTitle wx wy true
                          if not (gpuPortAvailable clientPort) then None
                          else
                              let pid =
                                  spawnWithWiring "wayland-window" 0 (heapSize 8388608L<bytes>) 65536L<bytes>
                                      (fun child ->
                                          let moved = gpuMovePort clientPort child
                                          if gpuPortAvailable moved then Some (moved, id, safeW, safeH) else None)
                                      waylandWindowProc endpointAbort
                              if int64 pid <> 0L then
                                  putS "[DESKTOP-HOME] attached real Wayland window title="; putS wlTitle; putS " origin="; putd wx; putS ","; putd wy; putS " "; putd safeW; putS "x"; putd safeH; nl ()
                                  Some serverPort
                              else
                                  gpuClosePort clientPort
                                  gpuCloseServerPorts [| serverPort |]
                                  None
                      | None -> None) |] }
    putS "[DESKTOP-HOME] ready\n"
    gpuHostedDesktop args.Display args.Width args.Height false uiFonts args.ThemeName overlay
    hvWaylandBridgeWatch 0
    if bridgeRing <> 0 then ringFree bridgeRing
    WifiMgr.unsubscribe wifiRing
    AppManager.closeClient args.AppMgr

let start (env: BootEnv) : ProcIdentity =
    // Wire DesktopHome's initial AppManager/1 lane; all child lanes are minted
    // dynamically on launch by profiles-provider via AppManager.mintClient.
    let browserNavRing = ringCreate 8
    let pendingLaunchRing = ringCreate 8
    let autoOpenStore = fwcfgFind "opt/fsc/auto-open-store" <> 0
    let struct (deskC, deskL) = AppManager.wireDynamicLane 0L<procidentity> allProfiles

    let providerAbort child =
        endpointAbort child
        if env.BrowserCa <> noFrozenBuf then bufFrozenReclaim env.BrowserCa child
        if env.FontPack <> noFrozenBuf then bufFrozenReclaim env.FontPack child
        if env.VmImage <> noFrozenBuf then bufFrozenReclaim env.VmImage child
        if env.SeedPackage <> noFrozenBuf then bufFrozenReclaim env.SeedPackage child
        if env.DotnetAppElf <> noFrozenBuf then bufFrozenReclaim env.DotnetAppElf child
        if env.DotnetAppPkg <> noFrozenBuf then bufFrozenReclaim env.DotnetAppPkg child

    let providerId =
        spawnWithWiring "profiles-provider" 0 (heapSize 33554432L<bytes>) 524288L<bytes>
            (fun child ->
                let movedDeskL = AppManager.moveLane deskL child
                let sharesOk =
                    (env.BrowserCa = noFrozenBuf || bufFrozenShare env.BrowserCa child) &&
                    (env.FontPack = noFrozenBuf || bufFrozenShare env.FontPack child) &&
                    (env.VmImage = noFrozenBuf || bufFrozenShare env.VmImage child) &&
                    (env.SeedPackage = noFrozenBuf || bufFrozenShare env.SeedPackage child) &&
                    (env.DotnetAppElf = noFrozenBuf || bufFrozenShare env.DotnetAppElf child) &&
                    (env.DotnetAppPkg = noFrozenBuf || bufFrozenShare env.DotnetAppPkg child)
                let movedFontFw = fwMovePort env.FontFwApps child false
                let movedWeb = netMoveWebFactory env.NetFactory child false
                if not (AppManager.laneValid movedDeskL && sharesOk && netWebFactoryValid movedWeb && Option.isSome movedFontFw) then None
                else
                    Some { Gate = env.Gate
                           WallClock = env.WallClock
                           NetFactory = movedWeb
                           BrowserCa = env.BrowserCa
                           FontPack = env.FontPack
                           FontFw = movedFontFw.Value
                           VmImage = env.VmImage
                           SeedPackage = env.SeedPackage
                           DotnetAppElf = env.DotnetAppElf
                           DotnetAppPkg = env.DotnetAppPkg
                           DotnetAppTitle = env.DotnetAppTitle
                           RboMinter = env.RboMinter
                           ContainersCfg = ContainersSvc.defaultConfig
                           SshCfg = env.SshCfg
                           BrowserNavRing = browserNavRing
                           PendingLaunchRing = pendingLaunchRing
                           CoKernelTriggerRing = env.CoKernelTriggerRing
                           InitialUrl = env.InitialUrl
                           InitialLanes = [| movedDeskL |] })
            providerRun providerAbort

    if int64 providerId = 0L then
        gpuClosePort env.Display
        if fwPortValid env.FontFwHome then fwClosePort env.FontFwHome
        if fwPortValid env.FontFwApps then fwClosePort env.FontFwApps
        AppManager.closeClient deskC
        putS "[DESKTOP-HOME] FAIL profiles-provider spawn\n"
        0L<procidentity>
    else
        let homeAbort child =
            endpointAbort child
            if env.FontPack <> noFrozenBuf then bufFrozenReclaim env.FontPack child
        let homeId =
            spawnWithWiring "desktop-home" 0 (heapSize 33554432L<bytes>) 524288L<bytes>
                (fun child ->
                    let boundDisplay = gpuMovePort env.Display child
                    let movedDeskC = AppManager.moveClient { deskC with Provider = providerId } child
                    let fontOk = env.FontPack = noFrozenBuf || bufFrozenShare env.FontPack child
                    let movedFontFw = fwMovePort env.FontFwHome child false
                    if not (gpuPortAvailable boundDisplay && AppManager.clientAvailable movedDeskC && fontOk && Option.isSome movedFontFw) then None
                    else
                        Some { Display = boundDisplay
                               Width = env.Width
                               Height = env.Height
                               ThemeName = env.ThemeName
                               WallClock = env.WallClock
                               RecTrigger = env.RecTrigger
                               PendingLaunchRing = pendingLaunchRing
                               AutoOpenStore = autoOpenStore
                               FontPack = env.FontPack
                               FontFw = movedFontFw.Value
                               AppMgr = movedDeskC })
                desktopRun homeAbort
        if int64 homeId = 0L then
            gpuClosePort env.Display
            if fwPortValid env.FontFwHome then fwClosePort env.FontFwHome
            AppManager.closeClient deskC
            putS "[DESKTOP-HOME] FAIL desktop-home spawn\n"
        homeId
