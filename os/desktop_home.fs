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
      VmImage: FrozenBuf
      RecTrigger: int
      InitialUrl: string
      SshCfg: SshTerm.Config.SshTargetConfig }

type private ProviderState =
    { Gate: Ring3Gate
      WallClock: int64
      NetFactory: WebFactory
      BrowserCa: FrozenBuf
      FontPack: FrozenBuf
      VmImage: FrozenBuf
      ContainersCfg: ContainersSvc.Config
      SshCfg: SshTerm.Config.SshTargetConfig
      BrowserNavRing: int
      InitialUrl: string
      Lanes: AppManager.Lane[]
      MobileAppMgr: AppManager.Client
      ContainersAppMgr: AppManager.Client
      ReplAppMgr: AppManager.Client }

let private allProfiles : AppManager.ProfileInfo[] =
    [| { Id = "browser"; Label = "Browser"; Badge = "Net · TLS"; DefaultW = 800; DefaultH = 590 }
       { Id = "containers"; Label = "Containers"; Badge = "Containers/1"; DefaultW = 740; DefaultH = 480 }
       { Id = "dinah-repl"; Label = "Dinah REPL"; Badge = "CapRpc"; DefaultW = 760; DefaultH = 480 }
       { Id = "ssh-term"; Label = "SSH Terminal"; Badge = "SSH · PTY"; DefaultW = 760; DefaultH = 490 }
       { Id = "mobile-home"; Label = "Mobile Home"; Badge = "Nested"; DefaultW = MobileHome.winW; DefaultH = MobileHome.winH } |]

let private isAppProfile (p: AppManager.ProfileInfo) = p.Id <> "mobile-home"
let private isBrowserOnly (p: AppManager.ProfileInfo) = p.Id = "browser"
let private allowAll (_p: AppManager.ProfileInfo) = true

let private panelBadge (id: string) : string =
    match id with
    | "browser" -> "Web"
    | "containers" -> "Dinah"
    | "dinah-repl" -> "CapRpc"
    | "ssh-term" -> "Linux"
    | "mobile-home" -> "Nested"
    | _ -> ""

let private windowOrigin (id: string) : struct (int * int) =
    match id with
    | "containers" -> struct (480, 60)
    | "dinah-repl" -> struct (240, 180)
    | "ssh-term" -> struct (420, 40)
    | "mobile-home" -> struct (860, 32)
    | _ -> struct (0, 0)

let private loadUiFonts (fontPack: FrozenBuf) : (Text.FontData * Text.FontData) option =
    if fontPack = noFrozenBuf || not (bufFrozenTake fontPack) then None
    else
        let result =
            match Fonts.openCatalog fontPack with
            | None -> None
            | Some cat ->
                let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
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
                                Some (regFace, boldFace)
        bufFrozenRelease fontPack
        result

type private ProfileSlot =
    { Id: string
      mutable Provisioned: bool
      mutable Generation: int
      mutable ExtraCount: int }

let private findSlot (slots: ProfileSlot[]) (profileId: string) : ProfileSlot option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < slots.Length do
        if slots.[i].Id = profileId then found <- Some slots.[i]
        i <- i + 1
    found

let private providerRun (st: ProviderState) =
    bufCapStrict ()
    // Take ownership of frozen grants from bootstrap so we can re-share them
    // onward to every profile instance launched through AppManager/1.
    if st.BrowserCa <> noFrozenBuf then bufFrozenTake st.BrowserCa |> ignore
    if st.FontPack <> noFrozenBuf then bufFrozenTake st.FontPack |> ignore
    if st.VmImage <> noFrozenBuf then bufFrozenTake st.VmImage |> ignore

    let profileSlots =
        Array.init allProfiles.Length (fun i ->
            { Id = allProfiles.[i].Id
              Provisioned = false
              Generation = 0
              ExtraCount = 0 })

    let mutable browserLaunched = false
    let mobileMgrLeft = ref (Some st.MobileAppMgr)
    let containersMgrLeft = ref (Some st.ContainersAppMgr)
    let replMgrLeft = ref (Some st.ReplAppMgr)

    let takeOpt (slot: AppManager.Client option ref) =
        match slot.Value with
        | Some c ->
            slot.Value <- None
            c
        | None -> AppManager.emptyClient

    let ensureDefaultProvisioned (profileId: string) =
        match findSlot profileSlots profileId with
        | Some slot ->
            if not slot.Provisioned then
                slot.Provisioned <- true
                if slot.Generation < 1 then slot.Generation <- 1
                putS "[APP-MGR] provisioned default profile "
                putS profileId
                putS " gen="
                putd slot.Generation
                putS "\n"
        | None -> ()

    let launchProfile (profileId: string) (handedPort: GpuPort) (w: int) (h: int) : ProcIdentity =
        match profileId with
        | "browser" ->
            ensureDefaultProvisioned profileId
            let navRing = if not browserLaunched then st.BrowserNavRing else 0
            browserLaunched <- true
            BrowserApp.startVmLiveSized st.Gate st.WallClock handedPort st.NetFactory st.BrowserCa st.FontPack st.VmImage st.InitialUrl w h navRing
        | "containers" ->
            ensureDefaultProvisioned profileId
            let pClient = takeOpt containersMgrLeft
            let cEnv: DinahWispApp.Env =
                { NetFactory = Some st.NetFactory
                  ContainersCfg = st.ContainersCfg
                  AppMgr = pClient
                  FontsBuf = st.FontPack }
            DinahWispApp.start handedPort w h cEnv
        | "dinah-repl" ->
            ensureDefaultProvisioned profileId
            let pClient = takeOpt replMgrLeft
            let rEnv: DinahReplApp.Env =
                { NetFactory = Some st.NetFactory
                  ContainersCfg = st.ContainersCfg
                  SshHost = st.SshCfg.Host
                  SshPort = st.SshCfg.Port
                  SshUser = st.SshCfg.User
                  SshPass = ""
                  AppMgr = pClient
                  MonoBuf = st.FontPack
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
        | "mobile-home" ->
            ensureDefaultProvisioned profileId
            let pClient = takeOpt mobileMgrLeft
            let mEnv: MobileHome.Env =
                { ClockOffsetMs = st.WallClock
                  FontPack = st.FontPack
                  AppMgr = pClient }
            MobileHome.start handedPort mEnv
        | _ ->
            gpuClosePort handedPort
            0L<procidentity>

    let activateProfile (profileId: string) (argCode: int) : bool =
        if profileId = "browser" && st.BrowserNavRing <> 0 then
            ringTryWriteWake st.BrowserNavRing argCode = 1
        else false

    let resetProfile (profileId: string) : bool =
        match findSlot profileSlots profileId with
        | Some slot ->
            slot.Generation <- slot.Generation + 1
            slot.Provisioned <- false
            putS "[APP-MGR] reset profile "
            putS profileId
            putS " gen="
            putd slot.Generation
            putS "\n"
            true
        | None -> false

    let createProfile (appId: string) : int =
        match findSlot profileSlots appId with
        | Some slot ->
            slot.ExtraCount <- slot.ExtraCount + 1
            putS "[APP-MGR] created extra profile "
            putS appId
            putS " #"
            putd slot.ExtraCount
            putS "\n"
            slot.ExtraCount
        | None -> 0

    let handlers: AppManager.ServeHandlers =
        { OnLaunch = launchProfile
          OnActivate = activateProfile
          OnReset = resetProfile
          OnCreate = createProfile }

    putS "[APP-MGR] provider ready (AppManager/1)\n"
    AppManager.serveLoop st.Lanes handlers

    if st.BrowserCa <> noFrozenBuf then bufFrozenRelease st.BrowserCa
    if st.FontPack <> noFrozenBuf then bufFrozenRelease st.FontPack
    if st.VmImage <> noFrozenBuf then bufFrozenRelease st.VmImage

type private HomeArgs =
    { Display: GpuPort
      Width: int
      Height: int
      ThemeName: string
      WallClock: int64
      RecTrigger: int
      FontPack: FrozenBuf
      AppMgr: AppManager.Client }

let private desktopRun (args: HomeArgs) =
    bufCapStrict ()
    let uiFonts = loadUiFonts args.FontPack
    let items = AppManager.list args.AppMgr
    let menuItems = Array.init items.Length (fun i -> (items.[i].Label, panelBadge items.[i].Id))
    let launchOne (idx: int) : GpuServerPort option =
        if idx < 0 || idx >= items.Length then None
        else
            let info = items.[idx]
            let struct (ox, oy) = windowOrigin info.Id
            let struct (clientPort, serverPort) = gpuWirePort true false false info.Label ox oy true
            if not (gpuPortAvailable clientPort) then None
            elif AppManager.launch args.AppMgr info.Id clientPort info.DefaultW info.DefaultH then
                Some serverPort
            else
                gpuCloseServerPorts [| serverPort |]
                None
    let panel: HostedPanel =
        { Items = menuItems
          WallClock = args.WallClock
          RecTrigger = args.RecTrigger
          OnBoot = fun () -> launchOne 0
          OnLaunch = fun idx ->
              if idx >= 0 && idx < items.Length && items.[idx].Id = "browser" then
                  AppManager.activate args.AppMgr "browser" 1 |> ignore
                  None
              else
                  launchOne idx
          OnActivate = fun idx ->
              if idx >= 0 && idx < items.Length then
                  AppManager.activate args.AppMgr items.[idx].Id 1 |> ignore }
    putS "[DESKTOP-HOME] ready\n"
    gpuHostedDesktop args.Display args.Width args.Height false uiFonts args.ThemeName panel
    AppManager.closeClient args.AppMgr

let start (env: BootEnv) : ProcIdentity =
    // Create the 4 capability-scoped AppManager/1 lanes BEFORE spawning either
    // process, then bind each endpoint pair cleanly to its owner.
    let browserNavRing = ringCreate 8
    let struct (deskC, deskL) = AppManager.wireLane 0L<procidentity> allProfiles allowAll
    let struct (mobC, mobL) = AppManager.wireLane 0L<procidentity> allProfiles isAppProfile
    let struct (ctrC, ctrL) = AppManager.wireLane 0L<procidentity> allProfiles isBrowserOnly
    let struct (replC, replL) = AppManager.wireLane 0L<procidentity> allProfiles allowAll

    let providerAbort child =
        endpointAbort child
        if env.BrowserCa <> noFrozenBuf then bufFrozenReclaim env.BrowserCa child
        if env.FontPack <> noFrozenBuf then bufFrozenReclaim env.FontPack child
        if env.VmImage <> noFrozenBuf then bufFrozenReclaim env.VmImage child

    let providerId =
        spawnWithWiring "profiles-provider" 0 (heapSize 8388608L<bytes>) 262144L<bytes>
            (fun child ->
                let movedDeskL = AppManager.moveLane deskL child
                let movedMobL = AppManager.moveLane mobL child
                let movedCtrL = AppManager.moveLane ctrL child
                let movedReplL = AppManager.moveLane replL child
                // Delegate the 3 child AppManager Clients to profiles-provider with
                // Provider stamped to child so it can hand them to launched apps.
                let mobC' = AppManager.delegateClient { mobC with Provider = child } child
                let ctrC' = AppManager.delegateClient { ctrC with Provider = child } child
                let replC' = AppManager.delegateClient { replC with Provider = child } child
                let sharesOk =
                    (env.BrowserCa = noFrozenBuf || bufFrozenShare env.BrowserCa child) &&
                    (env.FontPack = noFrozenBuf || bufFrozenShare env.FontPack child) &&
                    (env.VmImage = noFrozenBuf || bufFrozenShare env.VmImage child)
                let movedWeb = netMoveWebFactory env.NetFactory child false
                let lanesOk =
                    AppManager.laneValid movedDeskL &&
                    AppManager.laneValid movedMobL &&
                    AppManager.laneValid movedCtrL &&
                    AppManager.laneValid movedReplL
                if not (lanesOk && sharesOk && netWebFactoryValid movedWeb &&
                        AppManager.clientAvailable mobC' && AppManager.clientAvailable ctrC' && AppManager.clientAvailable replC') then None
                else
                    Some { Gate = env.Gate
                           WallClock = env.WallClock
                           NetFactory = movedWeb
                           BrowserCa = env.BrowserCa
                           FontPack = env.FontPack
                           VmImage = env.VmImage
                           ContainersCfg = ContainersSvc.defaultConfig
                           SshCfg = env.SshCfg
                           BrowserNavRing = browserNavRing
                           InitialUrl = env.InitialUrl
                           Lanes = [| movedDeskL; movedMobL; movedCtrL; movedReplL |]
                           MobileAppMgr = mobC'
                           ContainersAppMgr = ctrC'
                           ReplAppMgr = replC' })
            providerRun providerAbort

    if int64 providerId = 0L then
        gpuClosePort env.Display
        AppManager.closeClient deskC
        AppManager.closeClient mobC
        AppManager.closeClient ctrC
        AppManager.closeClient replC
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
                    if not (gpuPortAvailable boundDisplay && AppManager.clientAvailable movedDeskC && fontOk) then None
                    else
                        Some { Display = boundDisplay
                               Width = env.Width
                               Height = env.Height
                               ThemeName = env.ThemeName
                               WallClock = env.WallClock
                               RecTrigger = env.RecTrigger
                               FontPack = env.FontPack
                               AppMgr = movedDeskC })
                desktopRun homeAbort
        if int64 homeId = 0L then
            gpuClosePort env.Display
            AppManager.closeClient deskC
            putS "[DESKTOP-HOME] FAIL desktop-home spawn\n"
        homeId
