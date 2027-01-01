module DesktopHome

// Root Home app — NOT special, NOT inside os/kernel.fs.
//
// Receives only a generic BootEnv (one full-screen undecorated Display GpuPort
// plus generic root capabilities), builds the root AppManager/1 provider,
// runs the hosted compositor + dynamic OsPanel, and launches apps (including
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
      /// Optional wallpaper art, for desktop-home only. The caller releases it.
      Art: FrozenBuf[]
      FontFwHome: FwPort
      FontFwApps: FwPort
      VmImage: FrozenBuf
      /// Authority to run boot-supplied VMs. Unrelated to the browser's VmImage.
      Vm: MachinesVm.Plan option
      SeedPackage: FrozenBuf
      DotnetAppElf: FrozenBuf
      DotnetAppPkg: FrozenBuf
      DotnetAppTitle: string
      RboMinter: RboMinter
      RecTrigger: int
      SystemLinuxTriggerRing: int
      InitialUrl: string
      SshCfg: SshTerm.Config.SshTargetConfig
      /// Private lane to the host Render provider, for one signed worker image.
      /// Zero if absent. `start` takes ownership.
      RenderInstall: SendEndpoint
      /// That provider's lane for the root desktop's own frames, which may not be
      /// ready yet. `start` takes ownership.
      Scene: Render.Port option
      /// Mints that provider's lanes for the brokers of machine windows. Never give it
      /// to a guest. None without an installed worker. `start` takes ownership.
      MachineRenders: Render.Factory option
      /// Injected power action capability (Restart / Shut Down). None hides the power menu
      /// (e.g. in nested environments or when overridden by a parent host).
      PowerAction: (OsPanel.PowerAction -> unit) option }

/// The one executable image that may open Notes: its medium, borrowed from the
/// boot snapshot, and its sealed ImageRva >>> 16.
type private NotesBinding =
    { NotesMedia: FrozenBuf
      NotesUnit: int }

type private ProviderState =
    { Gate: Ring3Gate
      /// Size of the root desktop, which shows the machine windows.
      Width: int
      Height: int
      /// The root desktop holds a render factory for machines. Only this fact comes
      /// here, never the factory.
      RendersMachines: bool
      WallClock: int64
      NetFactory: WebFactory
      BrowserCa: FrozenBuf
      mutable FontPack: FrozenBuf
      FontFw: FwPort
      VmImage: FrozenBuf
      /// Authority to run boot-supplied VMs. Unrelated to the browser's VmImage.
      Vm: MachinesVm.Plan option
      SeedPackage: FrozenBuf
      DotnetAppElf: FrozenBuf
      DotnetAppPkg: FrozenBuf
      DotnetAppTitle: string
      RboMinter: RboMinter
      ContainersCfg: ContainersSvc.Config
      SshCfg: SshTerm.Config.SshTargetConfig
      BrowserNavRing: int
      PendingLaunchRing: int
      SystemLinuxTriggerRing: int
      InitialUrl: string
      Profiles: AppManager.ProfileInfo[]
      mutable Media: RunnerMenu.Media[]
      /// Names one app's game installation. Plain data: resolved only by MachinesNt.
      Game: NtGameGrant.Plan option
      Notes: NotesBinding option
      TraceInput: bool
      InitialLanes: AppManager.Lane[]
      /// Hands compositor server grants for machine windows to the root desktop.
      MachineWindows: SendEndpoint
      Updates: SystemUpdates.Server option
      /// Zero if absent. Used once and closed at startup, never granted to a client.
      RenderInstall: SendEndpoint }

let private panelProfiles : AppManager.ProfileInfo[] =
    [| { Id = "browser"; Label = "Browser"; Badge = "Net · TLS"; DefaultW = 800; DefaultH = 590; WindowFactory = false }
       { Id = "notes"; Label = "Notes"; Badge = "AppHost/1"; DefaultW = 540; DefaultH = 420; WindowFactory = false }
       { Id = "mobile-home"; Label = "Mobile Home"; Badge = "Nested"; DefaultW = MobileHome.winW; DefaultH = MobileHome.winH; WindowFactory = false }
       { Id = "cap-inspector"; Label = "Cap Inspector"; Badge = "Caps/1"; DefaultW = 540; DefaultH = 270; WindowFactory = false }
       { Id = "scoped-rdp"; Label = "Scoped RDP"; Badge = "Filtered"; DefaultW = MobileHome.winW; DefaultH = MobileHome.winH; WindowFactory = false }
       { Id = "network"; Label = "Network"; Badge = "Wi-Fi"; DefaultW = NetworkApp.WinW; DefaultH = NetworkApp.WinH; WindowFactory = false }
       { Id = "app-store"; Label = "App Store"; Badge = "Flathub"; DefaultW = AppStoreApp.StoreWinW; DefaultH = AppStoreApp.StoreWinH; WindowFactory = false }
       { Id = "containers"; Label = "Containers"; Badge = "Containers/1"; DefaultW = 740; DefaultH = 480; WindowFactory = false }
       { Id = "dinah-repl"; Label = "Dinah REPL"; Badge = "CapRpc"; DefaultW = 760; DefaultH = 480; WindowFactory = false }
       { Id = "ssh-term"; Label = "SSH Terminal"; Badge = "SSH · PTY"; DefaultW = 760; DefaultH = 490; WindowFactory = false }
       { Id = "machines"; Label = "Machines"; Badge = "Machines"; DefaultW = 940; DefaultH = 620; WindowFactory = false }
       { Id = "development"; Label = "Development"; Badge = "F#"; DefaultW = 800; DefaultH = 540; WindowFactory = false }
       { Id = "development-c"; Label = "C Development"; Badge = "Podman"; DefaultW = 800; DefaultH = 540; WindowFactory = false }
       { Id = "pkg-notes"; Label = "Notes (.rbo)"; Badge = "Packages/1"; DefaultW = 540; DefaultH = 380; WindowFactory = false }
       { Id = "logs"; Label = "Logs"; Badge = "System"; DefaultW = LogsApp.WinW; DefaultH = LogsApp.WinH; WindowFactory = false } |]

[<Literal>]
let private CrashLogArg = 3

// The linked native app is independent of this image's kernel. Its boot
// title labels the optional catalog slot, never a grant or an actor ID.
let private profilesForBoot width height =
    let profiles =
        Array.init panelProfiles.Length (fun i ->
            let info = panelProfiles.[i]
            if info.Id <> "machines" then info
            else
                // Fit small desktops, as for the native app below.
                { info with DefaultW = max 24 (min info.DefaultW (width - 48))
                            DefaultH = max 24 (min info.DefaultH (height - 100)) })
    let title = PalProbe.readFwStringTrimmed "opt/rbt-os/native-app-title" 40
    if title = "" then profiles
    else
        let app: AppManager.ProfileInfo =
            { Id = "native-app"; Label = title; Badge = "Native"
              DefaultW = max 24 (min 760 (width - 48))
              DefaultH = max 24 (min 420 (height - 100))
              WindowFactory = false }
        Array.append profiles [| app |]

let private findProfileIndex (allProfiles: AppManager.ProfileInfo[]) (profileId: string) : int =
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

let private panelBadge (info: AppManager.ProfileInfo) : string =
    match info.Id with
    | "browser" -> "Web"
    | "notes" -> "AppHost"
    | "cap-inspector" -> "Caps"
    | "scoped-rdp" -> "Filter"
    | "network" -> "Wi-Fi"
    | "logs" -> "System"
    | "app-store" -> "Store"
    | "containers" -> "Dinah"
    | "dinah-repl" -> "CapRpc"
    | "ssh-term" -> "Linux"
    | "machines" -> "Machines"
    | "development" -> "F#"
    | "development-c" -> "Podman"
    | "mobile-home" -> "Nested"
    | "pkg-notes" -> "RBO"
    | "dotnet-app" -> ".NET"
    | "native-app" -> "Native"
    | p when p.StartsWith("pwa:") -> "PWA"
    | _ -> if info.Badge = "" then "App" else info.Badge

let private windowOrigin (id: string) : struct (int * int) =
    match id with
    | "notes" -> struct (48, 68)
    | "cap-inspector" -> struct (48, 504)
    | "scoped-rdp" -> struct (410, 36)
    | "network" -> struct (360, 70)
    | "logs" -> struct (80, 44)
    | "app-store" -> struct (AppStoreApp.StoreOriginX, AppStoreApp.StoreOriginY)
    | "containers" -> struct (480, 60)
    | "dinah-repl" -> struct (240, 180)
    | "ssh-term" -> struct (420, 40)
    | "development" -> struct (100, 60)
    | "development-c" -> struct (140, 90)
    | "mobile-home" -> struct (812, 36)
    | "pkg-notes" -> struct (120, 90)
    | "dotnet-app" -> struct (160, 60)
    | p when p.StartsWith("pwa:") -> struct (200, 52)
    | _ -> struct (0, 0)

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
                match Fonts.desktopFace view false with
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
                                    match Fonts.desktopFace view true with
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

/// Raw Inter 400 and 600 for a managed guest. Unlike loadUiFonts, this only borrows
/// the pack, which the caller still holds afterwards.
let private guestFaces (fontPack: FrozenBuf) : (byte[] * byte[]) option =
    match Fonts.openCatalog fontPack with
    | None -> None
    | Some catalog -> Fonts.uiFaces (Fonts.grant catalog (Fonts.filterByGenerics [Fonts.SansSerif]))

type private ProfileSlot =
    { Id: string
      mutable Owner: BlockLease.OwnerGrant option
      mutable Generation: int
      mutable ExtraCount: int
      mutable DirGrant: VfsScope.Grant option }

let private findSlot (slots: ResizeArray<ProfileSlot>) (profileId: string) : ProfileSlot option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < slots.Count do
        if slots.[i].Id = profileId then found <- Some slots.[i]
        i <- i + 1
    found

/// The font pack and the load status, which is positive on success.
let private loadFontFile (tag: string) (client: FwClient) : struct (FrozenBuf * int) =
    let h = fwLoad client "fonts.rbtf" 30000000
    if h > 0 then
        let fb = bufFreeze h
        if fb <> noFrozenBuf then
            putS tag; putS " loaded fonts.rbtf ("
            putd (bufFrozenLength fb); putS " B)\n"
        else
            putS tag; putS " fonts.rbtf freeze failed\n"
            bufRelease h
        struct (fb, h)
    else
        putS tag; putS " fonts.rbtf load failed err="; putd h; nl ()
        struct (noFrozenBuf, h)

let private loadEspFonts (tag: string) (existing: FrozenBuf) (fw: FwPort) : FrozenBuf =
    if existing <> noFrozenBuf then
        if fwPortValid fw then fwClosePort fw
        existing
    elif not (fwPortValid fw) then noFrozenBuf
    else
        let struct (fonts, _) = loadFontFile tag (fwClientOpen fw)
        fwClosePort fw
        fonts

/// The connection or its volumes are gone, so asking for another file is
/// pointless. A timed-out client may still have a reply in flight.
let private firmwareGone (status: int) : bool =
    status = FW_ENOTCONN || status = FW_ETIMEDOUT || status = FW_ENOESP

/// Fetch the art which boot did not supply. It is decoration, so all files
/// together may delay the desktop only briefly.
let private loadEspArt (client: FwClient) : unit =
    let deadline = deadlineInMs 3000L<ms>
    let mutable art = 0
    while art < DesktopArt.count do
        if not (DesktopArt.has art) then
            // fwLoad takes a timeout of zero to mean forever.
            let left = int (remainingUs deadline)
            let h = if left > 0 then fwLoad client (DesktopArt.fileName art) left else FW_ETIMEDOUT
            if h > 0 then
                let mutable source = noFrozenBuf
                if bufLen h = DesktopArt.sourceBytes then
                    source <- bufFreeze h
                    // The service drops its own reference just after replying,
                    // and only a sole owner may freeze.
                    let mutable tries = 0
                    while source = noFrozenBuf && tries < 20 do
                        syncUntil Never (deadlineInMs 1L<ms>) |> ignore
                        source <- bufFreeze h
                        tries <- tries + 1
                if source = noFrozenBuf then
                    putS "[DESKTOP-HOME] unusable "; putS (DesktopArt.fileName art); nl ()
                    bufRelease h
                else DesktopArt.adopt art source |> ignore
            elif firmwareGone h then art <- DesktopArt.count
        art <- art + 1

/// Fonts first, then art, on one client: its state tracks the reply in flight.
let private loadHomeFiles (inheritedFonts: FrozenBuf) (fw: FwPort) : FrozenBuf =
    if not (fwPortValid fw) then inheritedFonts
    else
        let client = fwClientOpen fw
        let struct (fonts, status) =
            if inheritedFonts <> noFrozenBuf then struct (inheritedFonts, 0)
            else loadFontFile "[DESKTOP-HOME]" client
        if not (firmwareGone status) then loadEspArt client
        fwClosePort fw
        fonts

/// True when pkg-notes is bound to exactly `r` and nothing else.
let private notesBoundTo (store: Packages.PackageStore) (r: Packages.PackageRef) : bool =
    match Packages.profileRefs store "pkg-notes" with
    | Packages.Ok refs ->
        refs.Length = 1
        && refs.[0].Name = r.Name
        && refs.[0].Version = r.Version
        && refs.[0].DigestHex = r.DigestHex
    | Packages.Err _ -> false

/// Stage this boot's local seed and bind pkg-notes to its canonical ref. The
/// store may persist, so only the returned ref authorizes a native launch;
/// None means whatever an earlier boot left bound must not run.
let private stageSeedNotes (store: Packages.PackageStore) (seed: FrozenBuf) : Packages.PackageRef option =
    let failed (step: string) : Packages.PackageRef option =
        putS "[PACKAGES] WARN "; putS step; putS " failed\n"
        None
    if seed = noFrozenBuf then None
    else
        match bufFrozenBytes seed (bufFrozenLength seed) with
        | None -> failed "seed read"
        | Some rboBytes ->
            match Packages.beginStage store "pkg-notes" "1.0.0" Packages.TrustedManagedRbo [||] [| "app.rbo" |] with
            | Packages.Err _ -> failed "beginStage"
            | Packages.Ok stage ->
                match Packages.addAsset stage "app.rbo" rboBytes with
                | Packages.Err _ -> failed "addAsset"
                | Packages.Ok () ->
                    // The digest is recomputed from the seed bytes, even if already installed.
                    match Packages.commitStage stage with
                    | Packages.Err _ -> failed "commitStage"
                    | Packages.Ok pkgRef ->
                        // An exact binding needs no index write.
                        let bound =
                            notesBoundTo store pkgRef
                            || (match Packages.bindProfile store "pkg-notes" [| pkgRef |] with
                                | Packages.Ok _ -> true
                                | Packages.Err _ -> false)
                        if not bound then failed "bindProfile"
                        else
                            putS "[PACKAGES] committed pkg-notes@1.0.0 sha256="
                            putS (if pkgRef.DigestHex.Length > 12 then pkgRef.DigestHex.Substring(0, 12) else pkgRef.DigestHex)
                            putS " (TrustedManagedRbo)\n"
                            Some pkgRef

/// Boot parent only: fw_cfg has one shared cursor. The trusted launcher that wrote
/// the catalog may also write opt/fsc/home-notes (see HomeActivation.selectNotes).
/// The ID is resolved here, once, against the media of the same boot.
let private readNotes (media: RunnerMenu.Media[]) : NotesBinding option =
    let file = hvFwcfgFile "opt/fsc/home-notes"
    if file = 0L then None
    else
        let size = file >>> 16
        let selector =
            if size > int64 HomeActivation.maxSelector then Array.zeroCreate<byte> 0
            else
                fwcfgSel (int (file &&& 0xFFFFL))
                let data = Array.zeroCreate<byte> (int size)
                for i = 0 to data.Length - 1 do data.[i] <- byte (fwcfgByte ())
                data
        let ids = Array.init media.Length (fun i -> let (id, _, _) = media.[i] in id)
        match HomeActivation.selectNotes selector ids with
        | Some (struct (index, imageUnit)) ->
            let (id, _, data) = media.[index]
            putS "[HOME] Notes activation for "; putS id; putS " unit="; putd imageUnit; nl ()
            Some { NotesMedia = data; NotesUnit = imageUnit }
        | None ->
            putS "[HOME] invalid home-notes selector ignored\n"
            None

/// Runs in the NT worker, at most once. A separate function, so that the closure
/// copied into the worker can hold nothing but the worker's own client.
let private notesResources (client: AppManager.Client) : (unit -> int64) -> NtResources.Grant =
    NtResources.singleUse (fun _ ->
        let struct (shell, _) = HomeActivation.createWithNotes (ShellActivation.create ()) client
        let providers: NtResources.Providers =
            { Pad = None; Shell = Some shell; Print = None; Trust = None; Web = None }
        NtResources.create providers)

/// Runs in the provider, for each private launch of the bound medium. The lane can
/// only activate pkg-notes, and closes when the launch is revoked or retires.
let private notesWire (srv: AppManager.Server) (imageUnit: int) : NtRunner.LaunchWire =
    fun current onClose worker ->
        let struct (client, revoke) = AppManager.mintActivation srv "pkg-notes" current
        if not (AppManager.clientAvailable client) then [||]
        else
            // Registered first, so that a failed move cannot leave the lane open.
            onClose revoke
            let moved = AppManager.moveClient client worker
            if not (AppManager.clientAvailable moved) then [||]
            else
                let grant: Usermode.UmLaunchGrant =
                    { ImageUnit = imageUnit
                      Tcp = None
                      Resources = Some (notesResources moved)
                      SharedGroup = 0 }
                [| grant |]

/// Deliver the running generation's optional pure-code `Rbt.Gpu.rbo` package to the
/// direct shared-.text render host, or close the channel so built-in `Rbt.Gpu` activates.
/// Pure code carries no authority; capabilities come strictly from kernel endpoints.
let private installRenderRbo (tx: SendEndpoint) (storeOpt: Packages.PackageStore option) : unit =
    if int64 tx <> 0L then
        try
            let rboPkg : (Packages.PackageRef * byte[]) option =
                match storeOpt with
                | Some store when PackageDeployment.requiresGeneration () ->
                    match PackageDeployment.runningGeneration store with
                    | None -> None
                    | Some os ->
                        try
                            GenerationLoader.gpuRbo os
                        finally
                            InstalledDeployment.closeGeneration os
                | Some _ | None -> None
            match rboPkg with
            | None -> putS "[RENDER-INSTALL] using built-in shared-.text Rbt.Gpu\n"
            | Some (package, bytes) ->
                let image = CapRpc.freezeBytes bytes
                let sent = image <> noFrozenBuf && bufFrozenSend4 tx 1 0 image 0
                if image <> noFrozenBuf then bufFrozenRelease image
                if sent then
                    putS "[RENDER-INSTALL] Rbt.Gpu.rbo version="; putS package.Version
                    putS " bytes="; putd bytes.Length; nl ()
                else putS "[RENDER-INSTALL] WARN Rbt.Gpu.rbo not delivered\n"
        finally
            endpointCloseSend tx |> ignore

let private providerRun (st: ProviderState) =
    bufCapStrict ()
    // Take ownership of frozen grants from bootstrap so we can re-share them
    // onward to every profile instance launched through AppManager/1.
    if st.BrowserCa <> noFrozenBuf then bufFrozenTake st.BrowserCa |> ignore
    if st.FontPack <> noFrozenBuf then bufFrozenTake st.FontPack |> ignore
    st.FontPack <- loadEspFonts "[PROFILES]" st.FontPack st.FontFw
    if st.VmImage <> noFrozenBuf then bufFrozenTake st.VmImage |> ignore
    MachinesVm.take st.Vm
    if st.SeedPackage <> noFrozenBuf then bufFrozenTake st.SeedPackage |> ignore
    if st.DotnetAppElf <> noFrozenBuf then bufFrozenTake st.DotnetAppElf |> ignore
    if st.DotnetAppPkg <> noFrozenBuf then bufFrozenTake st.DotnetAppPkg |> ignore
    // All or none: after a failed take there is nothing to install or release.
    if not (RunnerMenu.take st.Media) then
        putS "[APP-MGR] WARN runner media unavailable\n"
        st.Media <- [||]

    let me =currentProcIdentity ()
    let allProfiles = st.Profiles
    let srv = AppManager.createServer me allProfiles st.InitialLanes
    let profileSvc = ProfileServices.createServer me
    let compilerInstalled = st.DotnetAppTitle = "rbtc" && st.DotnetAppElf <> noFrozenBuf && st.DotnetAppPkg <> noFrozenBuf
    let isNtInproc = st.DotnetAppElf <> noFrozenBuf && st.DotnetAppTitle.StartsWith("NT:")
    if st.DotnetAppElf <> noFrozenBuf && st.DotnetAppTitle <> "rbtc" then
        let label =
            if isNtInproc then
                let raw = st.DotnetAppTitle.Substring(3)
                if raw.Length > 0 then raw else "Win64 App"
            elif st.DotnetAppTitle.Length > 0 then st.DotnetAppTitle
            else "Avalonia"
        AppManager.addCatalogItem srv
            { Id = "dotnet-app"
              Label = label
              Badge = if isNtInproc then "Win64" else ".NET"
              DefaultW = if isNtInproc then 760 else 960
              DefaultH = if isNtInproc then 560 else 640
              WindowFactory = false }
        if isNtInproc then
            putS (NtInProcPersonality.NtRingZeroSyscall.formatDirectMarker ()); putS " app="; putS label; nl ()
        else
            putS "[DOTNET-APP] registered menu item "; putS label; nl ()
    // Only the provider owns the volume connection. Mount on first use,
    // after discovery; a failed persistent mount must not look like an empty project.
    let mutable projects: VfsScope.Grant option = None
    let openProject (id: string) =
        if projects.IsNone then
            let provider =
                if not developmentJfs then Some (VfsScope.createMemProvider ())
                elif partWaitScan (deadlineInMs 10000L<ms>) then RootVolume.mount () |> Option.map VolumeStore.volumeProvider
                else None
            match provider with
            | None -> putS "[DEV] workspace volume unavailable\n"
            | Some p ->
                match VfsScope.issueRootGrant p 1L "" VfsScope.ReadWrite 1073741824L 100000 with
                | VfsScope.Ok root ->
                    VfsScope.mkdir root "projects" |> ignore
                    match VfsScope.narrow root 2L "projects" VfsScope.ReadWrite 1073741824L 100000 with
                    | VfsScope.Ok grant -> projects <- Some grant
                    | VfsScope.Err _ -> putS "[DEV] cannot open projects directory\n"
                | VfsScope.Err _ -> putS "[DEV] workspace root unavailable\n"
        match projects with
        | None -> None
        | Some root ->
            VfsScope.mkdir root id |> ignore
            match VfsScope.narrow root 3L id VfsScope.ReadWrite 268435456L 50000 with
            | VfsScope.Ok grant -> Some grant
            | VfsScope.Err _ -> None
    let linuxStore = LinuxCompartments.createStore ()
    LinuxCompartments.seedDefaultCompartments linuxStore
    let mutable systemLinuxWoken = false
    let installRing = ringCreate 2
    let systemLinuxHookOpt : LinuxCompartments.SystemLinuxHook option =
        if st.SystemLinuxTriggerRing = 0 && kIsNull (hvSystemLinuxBridgeGetActive ()) then None
        else
            Some
                { OpenBuildProject = fun id ->
                      if id = "development-c" then openProject id |> Option.map LinuxCompartments.createPortalVfsFromScope
                      else None
                  SetVmRunning = fun spec start ->
                      let op =
                          match spec.Mode with
                          | LinuxCompartments.Persistent -> if start then 2 else 4
                          | LinuxCompartments.Ephemeral -> if start then 3 else 5
                          | LinuxCompartments.SystemLinux -> 0
                      op <> 0 && st.SystemLinuxTriggerRing <> 0 &&
                          HvCompose.triggerLinux st.SystemLinuxTriggerRing op spec.Id spec.Marking.Label spec.Marking.AccentRgb
                  // None means unknown, never stopped.
                  IsVmRunning = fun spec ->
                      if st.SystemLinuxTriggerRing = 0 || spec.Mode = LinuxCompartments.SystemLinux then None
                      else
                          let op = if spec.Mode = LinuxCompartments.Persistent then 7 else 8
                          HvCompose.queryLinux st.SystemLinuxTriggerRing op spec.Id spec.Marking.Label spec.Marking.AccentRgb
                  TryRollback = fun spec ->
                      spec.Mode = LinuxCompartments.Persistent && st.SystemLinuxTriggerRing <> 0 &&
                          HvCompose.triggerLinux st.SystemLinuxTriggerRing 6 spec.Id spec.Marking.Label spec.Marking.AccentRgb
                  EnsureConnected = fun () ->
                      let ctl = hvSystemLinuxBridgeGetActive ()
                      if hvSystemLinuxBridgeConnected ctl then true
                      else
                          if st.SystemLinuxTriggerRing <> 0 && not systemLinuxWoken then
                              systemLinuxWoken <- true
                              putS "[APP-MGR] waking lazy System Linux\n"
                              ringTryWriteWake st.SystemLinuxTriggerRing 1 |> ignore
                          putS "[APP-MGR] waiting for lazy System Linux port 5002...\n"
                          let ready = hvSystemLinuxWaitConnected (deadlineInMs 35000L<ms>)
                          putS (if ready then "[APP-MGR] System Linux port 5002 CONNECTED\n" else "[APP-MGR] System Linux port 5002 TIMEOUT\n")
                          ready
                  ArmInstall = fun () ->
                      let ctl = hvSystemLinuxBridgeGetActive ()
                      if installRing = 0 || kIsNull ctl then false
                      else
                          hvSystemLinuxInstallSubscribe ctl installRing
                          true
                  TakeInstall = fun () -> hvSystemLinuxInstallTake installRing
                  Transact = fun json timeoutMs ->
                      let ctl = hvSystemLinuxBridgeGetActive ()
                      if kIsNull ctl then LinuxCompartments.Err "System Linux not connected"
                      else
                          match hvSystemLinuxBridgeTransact ctl json timeoutMs with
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
    let linuxRpc = LinuxCompartments.createRpcServerWithSystemLinux me linuxStore true systemLinuxHookOpt
    putS "[APP-MGR] LinuxRun/1 CapRpc server ready\n"
    let svcScratch = pageAllocK ()

    let blockPoolOpt, closePool = AppStorage.openPool ()

    let vfsProvider = VfsScope.createProvider (VfsScope.memStore ())
    let vfsRootOpt =
        match VfsScope.issueRootGrant vfsProvider 1L "" VfsScope.ReadWrite (1024L * 1024L) 256 with
        | VfsScope.Ok g ->
            VfsScope.mkdir g "profiles" |> ignore
            Some g
        | VfsScope.Err _ -> None

    // Private AppHost/1 persisted app state association table (provider-only;
    // ZERO raw storage ever leaks to DesktopHome, MobileHome, or ScopedRdpHome).
    let appHostRoot = AppHost1.createRootHost vfsRootOpt
    let appStateSrv = AppHost1.createStateServer me appHostRoot

    // Root Packages/1 store backing dynamic .rbo apps (trusted provenance gate).
    // Only the local seed is trusted here; imports get no automatic trust.
    let pkgStoreOpt, closePackages = PackageDeployment.openStore st.NetFactory
    installRenderRbo st.RenderInstall pkgStoreOpt
    // Signed OS generations carry their own Notes, so a seed is never staged.
    let seedNotesRef =
        if PackageDeployment.requiresGeneration () then None
        else pkgStoreOpt |> Option.bind (fun store -> stageSeedNotes store st.SeedPackage)

    let appReg : AppRunner.Registry<GpuPort, ProcIdentity> = AppRunner.createRegistry ()
    let browserPwaHost : AppRunner.IPwaHost<GpuPort, ProcIdentity> =
        BrowserApp.createPwaHost st.Gate st.WallClock st.NetFactory st.BrowserCa st.FontPack st.VmImage
    // Same host authority; only adds the launch log.
    let pwaHost : AppRunner.IPwaHost<GpuPort, ProcIdentity> =
        { HostId = browserPwaHost.HostId
          SupportsMinimalChrome = browserPwaHost.SupportsMinimalChrome
          SupportsOriginLock = browserPwaHost.SupportsOriginLock
          LaunchPwa = fun (req: AppRunner.PwaLaunchRequest) (port: GpuPort) ->
              let pid = browserPwaHost.LaunchPwa req port
              putS "[APP-MGR] launched PWA "; putS req.AppId
              putS " host="; putS browserPwaHost.HostId
              putS " profile="; putS req.ProfileId
              putS " gen="; putd req.Generation
              putS " storage="; putS req.StorageVfsRoot
              putS " origins="; putd req.AllowedOrigins.Length; nl ()
              pid }
    let pwaRunner = AppRunner.pwaRunner pwaHost

    // Runner entries have no ProfileSlot: their provider owns their storage.
    // Only a persistent pool has a close; the temporary RAM pool is not durable.
    let durablePool = if closePool.IsSome then blockPoolOpt else None
    // Matched by the medium itself. No other medium's launches are wired.
    let notesFor (medium: FrozenBuf) : NtRunner.LaunchWire option =
        match st.Notes with
        | Some notes when notes.NotesMedia = medium -> Some (notesWire srv notes.NotesUnit)
        | _ -> None
    let menu = RunnerMenu.installWithGrants notesFor st.Gate st.WallClock st.Media appReg durablePool
    for i = 0 to menu.Entries.Length - 1 do
        AppManager.addCatalogItem srv menu.Entries.[i].Info

    let queueProfile (profileId: string) (argCode: int) : bool =
        if st.PendingLaunchRing = 0 then false
        else
            let idx = findProfileIndex allProfiles profileId
            if idx >= 0 then
                putS "[APP-MGR] queued launch "; putS profileId; nl ()
                ringTryWriteWake st.PendingLaunchRing ((idx <<< 16) ||| (argCode &&& 0xFFFF)) = 1
            else false

    // Machines/1: this process composes the providers it has authority for.
    // Clients name a machine's provider only by its token, never by a label.
    let machineGrants = ResizeArray<struct (int64 * MachineProtocol.Provider)>()
    // Tokens which name the same authority after a reboot. Only their pins are saved.
    let durableTokens = ResizeArray<int64>()
    let delegateMachines (token: int64) (durable: bool) (provider: MachineProtocol.Provider) : unit =
        machineGrants.Add (struct (token, provider))
        if durable then durableTokens.Add token
        putS "[MACHINES] delegated "; putS provider.Label; nl ()
    // Process serials are positive and not reused within a boot. The top bits
    // keep each kind of grant in its own range.
    let sessionTag = int64 me >>> 32
    let openContainers () = queueProfile "containers" 0
    delegateMachines (0x1000000000000000L ||| sessionTag) false
        (MachinesLinux.create linuxStore systemLinuxHookOpt openContainers)
    let mutable closeNt: (unit -> unit) option = None
    if menu.Providers.Length > 0 then
        // The volume's ID identifies this installation. Only a missing volume is
        // created; after any other error the grant lasts for this session.
        let installation =
            match durablePool with
            | None -> None
            | Some cat ->
                let name = "machines/nt-installation"
                let opened =
                    match BlockPool.openOwner cat name with
                    | BlockPool.Err BlockPool.NotFound -> BlockPool.provisionVolume cat name 1 1
                    | other -> other
                match opened with
                | BlockPool.Ok owner ->
                    let id = BlockLease.volumeId owner
                    if id > 0L && id < 0x1000000000000000L then Some id else None
                | BlockPool.Err _ -> None
        let struct (token, durable) =
            match installation with
            | Some id -> struct (0x2000000000000000L ||| id, true)
            | None ->
                putS "[MACHINES] no durable NT installation; its pins last for this session\n"
                struct (0x3000000000000000L ||| sessionTag, false)
        let (provider, close) =
            MachinesNt.create menu appReg durablePool st.Game (MachineWindows.openFactory st.MachineWindows)
        closeNt <- Some close
        delegateMachines token durable provider
    if st.Vm.IsSome then
        delegateMachines (MachinesVm.grantToken st.Vm) (MachinesVm.durableGrant st.Vm)
            (MachinesVm.create st.Vm (MachineWindows.openWindow st.MachineWindows))
    let environments =
        MachinesEnvironment.register pkgStoreOpt durablePool st.Gate st.MachineWindows
            st.Width st.Height st.RendersMachines st.RboMinter delegateMachines
    putS "[MACHINES] providers ready count="; putd machineGrants.Count; nl ()
    let isDurable (token: int64) : bool =
        let mutable found = false
        for i = 0 to durableTokens.Count - 1 do
            if durableTokens.[i] = token then found <- true
        found
    let pins = MachinePins.create srv durablePool isDurable
    let machines = MachineServer.create (machineGrants.ToArray()) (Some (MachinePins.service pins))
    MachinesEnvironment.bindLifetime environments machines
    let refreshPins () = MachinePins.refresh pins (MachineServer.pins machines)
    MachineServer.onChanged machines refreshPins
    refreshPins ()

    // Ids installed through registerPwa. Other registry entries and built-in
    // profiles never count as an already-installed PWA.
    let installedPwas = ResizeArray<string>()
    let isInstalledPwa (appId: string) : bool =
        let mutable found = false
        let mutable i = 0
        while not found && i < installedPwas.Count do
            if installedPwas.[i] = appId then found <- true
            i <- i + 1
        found

    let profileSlots = ResizeArray<ProfileSlot>()
    for i = 0 to allProfiles.Length - 1 do
        profileSlots.Add
            { Id = allProfiles.[i].Id
              Owner = None
              Generation = 1
              ExtraCount = 0
              DirGrant = None }

    // Grants come from the installed manifest, which registration canonicalized.
    // Only new profiles get them; a reset profile stays without grants.
    let createPwaProfile (app: AppRunner.AppManifest) (profileId: string) (displayName: string) =
        AppRunner.createProfileWithPolicy appReg app.AppId profileId displayName app.DeclaredCaps ("origins:" + app.OriginAllowlist.[0])

    let registerPwa (appId: string) (name: string) (startUrl: string) (origin: string) : bool =
        if isInstalledPwa appId then true
        elif (AppRunner.getApp appReg appId).IsSome || (findSlot profileSlots appId).IsSome then
            putS "[APP-MGR] WARN PWA register failed: app id already in use"; nl ()
            false
        else
            let manifest : AppRunner.AppManifest =
                { AppId = appId
                  Name = name
                  Requirement = AppRunner.PwaRequirement
                  ArtifactRef = startUrl
                  DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
                  OriginAllowlist = [| origin |]
                  MinimalChrome = true
                  PackageVersion = None }
            match AppRunner.registerApp appReg pwaRunner manifest with
            | AppRunner.Err e ->
                putS "[APP-MGR] WARN PWA register failed: "; putS e; nl ()
                false
            | AppRunner.Ok _ ->
                let created =
                    match AppRunner.getApp appReg appId with
                    | Some app -> createPwaProfile app "default" "Default"
                    | None -> AppRunner.Err "app not found"
                match created with
                | AppRunner.Err e ->
                    putS "[APP-MGR] WARN PWA default profile failed: "; putS e; nl ()
                    false
                | AppRunner.Ok spec ->
                    installedPwas.Add appId
                    profileSlots.Add
                        { Id = appId
                          Owner = None
                          Generation = 1
                          ExtraCount = 0
                          DirGrant = None }
                    AppManager.addCatalogItem srv
                        { Id = appId
                          Label = name
                          Badge = "PWA"
                          DefaultW = 820
                          DefaultH = 600
                          WindowFactory = false }
                    putS "[APP-MGR] installed PWA "; putS appId
                    putS " name=\""; putS name
                    putS "\" url="; putS startUrl
                    putS " origin="; putS origin
                    putS " storage="; putS spec.VfsRootPath; putS "/pwa-storage\n"
                    true

    let mutable browserLaunched = false

    let ensureDefaultProvisioned (profileId: string) =
        match findSlot profileSlots profileId, blockPoolOpt with
        | Some slot, Some cat when slot.Owner.IsNone ->
            let volName = AppStorage.defaultName profileId
            match AppStorage.openAppVolume cat volName with
            | BlockPool.Err _ ->
                putS "[APP-MGR] cannot open profile blocks "; putS volName; nl ()
            | BlockPool.Ok owner ->
                slot.Owner <- Some owner
                match vfsRootOpt with
                | Some root ->
                    let appDir = "profiles/" + profileId
                    let genDir = appDir + "/gen" + string slot.Generation
                    VfsScope.mkdir root appDir |> ignore
                    VfsScope.mkdir root genDir |> ignore
                    match VfsScope.narrow root (int64 slot.Generation + 10L) genDir VfsScope.ReadWrite (64L * 1024L) 32 with
                    | VfsScope.Ok g ->
                        slot.DirGrant <- Some g
                    | VfsScope.Err _ -> ()
                | None -> ()
                putS "[APP-MGR] opened default profile "
                putS profileId
                putS " gen="
                putd slot.Generation
                putS " vol="
                putS volName
                nl ()
        | _ -> ()

    let launchProfile (profileId: string) (handedPort: GpuPort) (w: int) (h: int) (argCode: int) : ProcIdentity =
        // Server-side `filterApps` + `denyCapabilities` enforcement inside `profiles-provider`:
        // scoped compositor slots CANNOT launch disallowed profiles even via forged raw IPC.
        if not (AppHost1.isAppAllowedForSlotArg profileId argCode) then
            gpuClosePort handedPort
            putS "[APPHOST] server_filter_deny app="; putS profileId
            putS " slot="; putS (AppHost1.slotNameForArg argCode); nl ()
            0L<procidentity>
        else
        let slotDeniedMask = AppHost1.deniedCapMaskForSlotArg argCode
        if slotDeniedMask <> 0 then
            AppHost1.applySlotDeniedCaps appHostRoot profileId slotDeniedMask
        match profileId with
        | "native-app" ->
            NativeWindowHost.spawn handedPort None w h st.TraceInput
        | "browser" ->
            ensureDefaultProvisioned profileId
            let navRing = if not browserLaunched then st.BrowserNavRing else 0
            browserLaunched <- true
            let pwaInstaller = AppManager.mintPwaInstaller srv
            let installerOpt = if AppManager.clientAvailable pwaInstaller then Some pwaInstaller else None
            let netRevoked = AppHost1.isNetRevoked appHostRoot "browser"
            BrowserApp.startVmLiveSizedRevocable st.Gate st.WallClock handedPort st.NetFactory st.BrowserCa st.FontPack st.VmImage st.InitialUrl w h navRing installerOpt netRevoked (Some (AppHost1.registerNetRevoker appHostRoot "browser"))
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
                  InstallRing = if systemLinuxHookOpt.IsSome then installRing else 0
                  AppMgr = pClient
                  FontsBuf = st.FontPack }
            AppStoreApp.start handedPort w h sEnv
        | "machines" ->
            NativeWindowHost.spawnMachines handedPort (MachineServer.mint machines) w h
        | "notes" ->
            ensureDefaultProvisioned profileId
            let slotName = AppHost1.slotNameForArg argCode
            let struct (sharedAttach, _) = AppHost1.recordAttach appHostRoot "notes" slotName
            let stateCli = AppHost1.mintStateClient appStateSrv "notes" slotName
            AppHost1.startNotes handedPort w h st.FontPack stateCli slotName sharedAttach
        | "cap-inspector" ->
            ensureDefaultProvisioned profileId
            let slotName = AppHost1.slotNameForArg argCode
            AppHost1.recordAttach appHostRoot "cap-inspector" slotName |> ignore
            let stateCli = AppHost1.mintInspectorStateClient appStateSrv slotName
            AppHost1.startCapInspector handedPort w h st.FontPack stateCli slotName
        | "mobile-home" ->
            ensureDefaultProvisioned profileId
            AppHost1.recordAttach appHostRoot "mobile-home" "desktop-composit" |> ignore
            let isMobileAllowed (p: AppManager.ProfileInfo) =
                AppHost1.isAppAllowedForSlotArg p.Id AppHost1.SlotArgMobile
            let onMobileClose () =
                AppHost1.revokeSlotSessions appHostRoot appStateSrv "mobile-subsurface" "mobile-home" |> ignore
            let pClient =
                AppManager.mintScopedClient srv isMobileAllowed (Some AppHost1.SlotArgMobile) 0 (Some onMobileClose)
            let mEnv: MobileHome.Env =
                { ClockOffsetMs = st.WallClock
                  FontPack = st.FontPack
                  AppMgr = pClient
                  ScopedRdp = false }
            MobileHome.start handedPort mEnv
        | "scoped-rdp" ->
            ensureDefaultProvisioned profileId
            AppHost1.recordAttach appHostRoot "scoped-rdp" "desktop-composit" |> ignore
            let isScopedRdpAllowed (p: AppManager.ProfileInfo) =
                AppHost1.isAppAllowedForSlotArg p.Id AppHost1.SlotArgScopedRdp
            let onScopedRdpClose () =
                AppHost1.revokeSlotSessions appHostRoot appStateSrv "scoped-rdp-subsurface" "scoped-rdp" |> ignore
            let pClient =
                AppManager.mintScopedClient srv isScopedRdpAllowed (Some AppHost1.SlotArgScopedRdp)
                    (AppHost1.deniedCapMaskForSlotArg AppHost1.SlotArgScopedRdp) (Some onScopedRdpClose)
            let mEnv: MobileHome.Env =
                { ClockOffsetMs = st.WallClock
                  FontPack = st.FontPack
                  AppMgr = pClient
                  ScopedRdp = true }
            MobileHome.start handedPort mEnv
        | "pkg-notes" ->
            ensureDefaultProvisioned profileId
            let session =
                match findSlot profileSlots profileId with
                | Some slot ->
                    match slot.Owner with
                    | Some owner ->
                        match BlockLease.delegateSession owner true with
                        | BlockLease.Ok grant -> Some (slot, grant)
                        | BlockLease.Err _ -> None
                    | None -> None
                | None -> None
            let signed = PackageDeployment.requiresGeneration ()
            // A persisted binding alone is not authority to run native code.
            let seedCurrent =
                match pkgStoreOpt, seedNotesRef with
                | Some store, Some seedRef -> notesBoundTo store seedRef
                | _ -> false
            let refuse (reason: string) : (Packages.PackageRef * TrustedRbo) option =
                putS "[PKG-APP] FAIL "
                putS reason
                putS "\n"
                None
            // Verify the running generation again for each launch. Nothing else
            // authorizes native code here, and a failure never falls back.
            let admitSigned (store: Packages.PackageStore) : (Packages.PackageRef * TrustedRbo) option =
                match PackageDeployment.runningGeneration store with
                | None -> refuse "no verified running generation"
                | Some os ->
                    // The minted handle is a private copy, so the lease can end here.
                    let minted =
                        try
                            GenerationLoader.mintNotes st.RboMinter os
                        finally
                            InstalledDeployment.closeGeneration os
                    match minted with
                    | Some _ -> minted
                    | None -> refuse "no valid pkg-notes in the running generation"
            let admitSeed (store: Packages.PackageStore) : (Packages.PackageRef * TrustedRbo) option =
                match Packages.delegateClosure store "pkg-notes" with
                | Packages.Err _ -> refuse "no pkg-notes package committed"
                | Packages.Ok closure ->
                    match Packages.resolve closure "pkg-notes" with
                    | Packages.Err _ -> refuse "resolve pkg-notes"
                    | Packages.Ok view ->
                        match Packages.manifest view with
                        | Packages.Err _ -> refuse "pkg-notes manifest"
                        | Packages.Ok m ->
                            match Packages.requireTrustedRboHandle st.RboMinter view "app.rbo" with
                            | Packages.Err _ -> refuse "untrusted or missing app.rbo"
                            | Packages.Ok rbo -> Some (m.Ref, rbo)
            let admitted =
                match pkgStoreOpt, session with
                | Some _, _ when not signed && not seedCurrent -> refuse "no pkg-notes seed admitted this boot"
                | _, None -> refuse "profile block store unavailable"
                | None, _ -> refuse "no Packages/1 store"
                | Some store, Some _ -> if signed then admitSigned store else admitSeed store
            match admitted, session with
            | Some (pkgRef, rbo), Some (slot, grant) ->
                let imgOpt = PkgAppHost.loadTrusted rbo
                rboRelease rbo
                match imgOpt with
                | None ->
                    putS "[PKG-APP] FAIL RBP1 link rejected\n"
                    gpuClosePort handedPort
                    0L<procidentity>
                | Some img ->
                    let storeClient = ProfileServices.mintClient profileSvc profileId slot.Generation (Some grant) slot.DirGrant None
                    let id = PkgAppHost.start handedPort w h img pkgRef storeClient (guestFaces st.FontPack) None None
                    // start releases the image on failure. On success the child
                    // holds its own reference; this drops ours.
                    if id <> 0L<procidentity> then PkgAppHost.release img
                    id
            | _ ->
                gpuClosePort handedPort
                0L<procidentity>
        | "development" | "development-c" ->
            match openProject profileId with
            | None ->
                gpuClosePort handedPort
                0L<procidentity>
            | Some project ->
                let isC = profileId = "development-c"
                let build () =
                    match systemLinuxHookOpt with
                    | None -> Error "System Linux unavailable"
                    | Some hook ->
                        let openGrant id =
                            if id = profileId then Some (LinuxCompartments.createPortalVfsFromScope project)
                            else None
                        match LinuxCompartments.buildPodmanProject openGrant hook.EnsureConnected hook.Transact profileId with
                        | LinuxCompartments.Ok row -> Ok row
                        | LinuxCompartments.Err reason -> Error reason
                let kind = if isC then ProfileServices.PodmanC build else ProfileServices.FSharp
                let client = ProfileServices.mintClient profileSvc profileId 1 None (Some project) (Some kind)
                let host = if compilerInstalled && not isC then st.DotnetAppElf else noFrozenBuf
                let pkg = if compilerInstalled && not isC then st.DotnetAppPkg else noFrozenBuf
                DevelopmentApp.start st.Gate handedPort w h host pkg client isC st.FontPack
        | "dotnet-app" ->
            if st.DotnetAppElf = noFrozenBuf || st.DotnetAppTitle = "rbtc" then
                putS "[DOTNET-APP] FAIL no application ELF\n"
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
                    let (diskReg, cleanupDisks) = AppStorage.openDiskAdmin ()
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
                            let workerRes =
                                if isNtInproc then
                                    putS (NtInProcPersonality.NtRingZeroSyscall.formatDirectMarker ()); putS " ring=rbt_ring_35p\n"
                                    PalProbe.openRingSurfaceWorker gate elfBytes pkgOpt ww hh 1048576
                                else
                                    PalProbe.openSurfaceWorker gate elfBytes pkgOpt ww hh 1048576
                            match workerRes with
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
            match RunnerMenu.find menu profileId with
            | Some entry ->
                // Hand over the window only; no profile blocks or directories.
                match entry.Launch w h handedPort with
                | AppRunner.Ok pid when int64 pid <> 0L ->
                    putS "[APP-MGR] launched runner app "; putS profileId; nl ()
                    pid
                | result ->
                    putS "[APP-MGR] FAIL runner launch "; putS profileId; putS ": "
                    putS (match result with AppRunner.Err e -> e | AppRunner.Ok _ -> "no process"); nl ()
                    gpuClosePort handedPort
                    0L<procidentity>
            | None ->
                match AppRunner.getApp appReg profileId with
                | Some _ ->
                    ensureDefaultProvisioned profileId
                    match AppRunner.launch appReg profileId "default" w h handedPort with
                    | AppRunner.Ok pid -> pid
                    | AppRunner.Err e ->
                        putS (if isInstalledPwa profileId then "[APP-MGR] FAIL PWA launchViaHost " else "[APP-MGR] FAIL app launch ")
                        putS profileId; putS ": "; putS e; nl ()
                        gpuClosePort handedPort
                        0L<procidentity>
                | None ->
                    gpuClosePort handedPort
                    0L<procidentity>

    let activateProfile (profileId: string) (argCode: int) : bool =
        if MachinePins.activate pins profileId then true
        elif profileId = "browser" && st.BrowserNavRing <> 0 then
            ringTryWriteWake st.BrowserNavRing argCode = 1
        else queueProfile profileId argCode

    let resetSlotProfile (profileId: string) : bool =
        match findSlot profileSlots profileId with
        | Some slot when AppStorage.removeDefault blockPoolOpt profileId ->
            ProfileServices.revokeForProfile profileSvc profileId
            match slot.DirGrant with
            | Some g -> VfsScope.revoke g
            | None -> ()
            slot.DirGrant <- None
            slot.Owner <- None
            slot.Generation <- slot.Generation + 1
            match AppRunner.getApp appReg profileId with
            | Some _ ->
                match AppRunner.resetProfile appReg profileId "default" with
                | AppRunner.Ok updated ->
                    putS "[APP-MGR] reset PWA "; putS profileId
                    putS " gen="; putd updated.Generation
                    putS " storage="; putS updated.VfsRootPath; putS "/pwa-storage"
                    putS " wipes="; putd (AppRunner.getWipeCount appReg)
                    putS " net="; putS updated.NetPolicy; nl ()
                | AppRunner.Err e ->
                    putS "[APP-MGR] WARN PWA reset failed: "; putS e; nl ()
            | None -> ()
            putS "[APP-MGR] reset profile "
            putS profileId
            putS " gen="
            putd slot.Generation
            putS " (blocks zeroed)\n"
            true
        | _ -> false

    // A runner entry never falls through to the profile slots, even when it has
    // nothing to reset.
    let resetProfile (profileId: string) : bool =
        match RunnerMenu.find menu profileId with
        | Some entry ->
            match entry.Reset with
            | Some reset ->
                let ok = reset ()
                putS (if ok then "[APP-MGR] reset runner app " else "[APP-MGR] FAIL runner reset ")
                putS profileId; nl ()
                if ok then refreshPins ()
                ok
            | None ->
                putS "[APP-MGR] runner app has no reset: "; putS profileId; nl ()
                false
        | None -> resetSlotProfile profileId

    let newExtra (slot: ProfileSlot) cat =
        match AppStorage.createExtra cat slot.Id slot.ExtraCount with
        | None -> false
        | Some next ->
            slot.ExtraCount <- next
            true

    let createProfile (appId: string) : int =
        match findSlot profileSlots appId, blockPoolOpt with
        | Some slot, Some cat when newExtra slot cat ->
            match AppRunner.getApp appReg appId with
            | Some app ->
                let extraProfileId = AppStorage.extraId slot.ExtraCount
                let extraDisplay = "Profile " + string slot.ExtraCount
                match createPwaProfile app extraProfileId extraDisplay with
                | AppRunner.Ok spec ->
                    putS "[APP-MGR] created PWA profile "; putS appId
                    putS "/"; putS extraProfileId
                    putS " gen="; putd spec.Generation
                    putS " storage="; putS spec.VfsRootPath; putS "/pwa-storage\n"
                | AppRunner.Err e ->
                    putS "[APP-MGR] WARN PWA createProfile failed: "; putS e; nl ()
            | None -> ()
            putS "[APP-MGR] created extra profile "
            putS appId
            putS " #"
            putd slot.ExtraCount
            nl ()
            slot.ExtraCount
        | _ -> 0

    // Reached only over the root desktop's private lane. AppManager/1 clients
    // cannot name these operations.
    let withStore (run: Packages.PackageStore -> bool) : bool =
        match pkgStoreOpt with
        | Some store -> run store
        | None ->
            putS "[UPDATES] no package store\n"
            false
    // A previously seen candidate is never an invitation to fetch again,
    // even if the disk becomes unreadable. Promotion reopens and verifies it.
    let mutable retainedId = 0L
    let candidateId () =
        if not (PackageDeployment.requiresGeneration ()) then -1L
        else
            if retainedId = 0L then
                let struct (_, _, candidate) = PackageDeployment.generationIds ()
                retainedId <- candidate
            retainedId
    let withCandidate expected consume =
        withStore (fun store ->
            match PackageDeployment.candidateGeneration store with
            | None -> false
            | Some g ->
                if InstalledDeployment.generation g = expected then consume store g
                else
                    InstalledDeployment.closeGeneration g
                    false)
    let updateOps: SystemUpdates.Operations =
        { Status = PackageDeployment.status
          Candidate = candidateId
          PreviewActive = MachinesEnvironment.previewActive environments
          Retain = fun () -> withStore (PackageDeployment.retain st.NetFactory)
          Preview = fun expected ->
              withCandidate expected (fun _ g ->
                  // The VM owner consumes the lease even on launch refusal.
                  match MachinesEnvironment.openPreview environments g with
                  | Ok _ -> true
                  | Error reason ->
                      putS "[UPDATES] preview refused: "; putS reason; nl ()
                      false)
          CancelPreview = MachinesEnvironment.cancelPreview environments
          Promote = fun expected ->
              withCandidate expected (fun store g ->
                  try
                      let staged = PackageDeployment.promote store g
                      if staged then retainedId <- 0L
                      staged
                  finally
                      InstalledDeployment.closeGeneration g)
          UpdateSlots = fun () -> withStore (PackageDeployment.update st.NetFactory)
          Revert = fun () -> withStore PackageDeployment.rollback
          Confirm = fun () -> withStore PackageDeployment.confirm
          Reboot = fun () ->
              withStore (fun _ ->
                  putS "[UPDATES] restarting\n"
                  match closePackages with
                  | Some close -> close ()
                  | None -> ()
                  acpiReboot ()
                  false) }

    let handlers: AppManager.ServeHandlers =
        { OnLaunch = launchProfile
          OnActivate = activateProfile
          OnReset = resetProfile
          OnCreate = createProfile
          OnRegisterPwa = registerPwa
          AddServices = fun events ->
              if not (kIsNull svcScratch) then
                  ProfileServices.addRequests profileSvc svcScratch events
                  AppHost1.addStateRequests appStateSrv svcScratch events
              LinuxCompartments.addRpcRequests linuxRpc events
              RunnerMenu.addRequests menu events
              MachineServer.addRpcRequests machines events
              match st.Updates with
              | Some lane -> SystemUpdates.addRequests lane updateOps events
              | None -> ()
              MachinesEnvironment.addRequests environments events }

    putS "[APP-MGR] provider ready (AppManager/1)\n"
    AppManager.serveLoop srv handlers

    // Before the runners, pools and stores which the machine providers use.
    MachineServer.closeServer machines
    MachinePins.close pins
    // Joins every runner process, so nothing uses the media afterwards.
    RunnerMenu.close menu
    match closeNt with
    | Some close -> close ()
    | None -> ()
    RunnerMenu.release st.Media
    endpointCloseSend st.MachineWindows |> ignore
    match st.Updates with
    | Some lane -> SystemUpdates.closeServer lane
    | None -> ()
    LinuxCompartments.closeRpcServer linuxRpc
    if st.SystemLinuxTriggerRing <> 0 then ringTryWriteWake st.SystemLinuxTriggerRing 0 |> ignore
    if installRing <> 0 then
        hvSystemLinuxInstallSubscribe (hvSystemLinuxBridgeGetActive ()) 0
        ringFree installRing
    ProfileServices.closeAll profileSvc
    AppHost1.closeStateServer appStateSrv
    match closePackages with
    | Some close -> close ()
    | None -> ()
    match closePool with
    | Some close -> close ()
    | None -> ()
    if not (kIsNull svcScratch) then pageFreeK svcScratch
    if st.BrowserCa <> noFrozenBuf then bufFrozenRelease st.BrowserCa
    if st.FontPack <> noFrozenBuf then bufFrozenRelease st.FontPack
    if st.VmImage <> noFrozenBuf then bufFrozenRelease st.VmImage
    MachinesVm.release st.Vm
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
      InitialProfile: string
      FontPack: FrozenBuf
      Art: FrozenBuf[]
      FontFw: FwPort
      AppMgr: AppManager.Client
      MachineWindows: RecvEndpoint
      Updates: SystemUpdates.Client option
      UpdateFlags: int
      /// Only for composing this desktop's windows, never granted to a client.
      Scene: Render.Port option
      /// Opens render lanes for nested machines. Used only inside the compositor,
      /// which owns it from here on and closes it; no client ever holds it.
      MachineRenders: Render.Factory option
      PowerAction: (OsPanel.PowerAction -> unit) option }

let openWaylandWindow width height () : GpuServerPort option =
    match hvWaylandBridgeTryPopOpen () with
    | Some (id, wlW, wlH, wlTitle, label, accent) ->
        let maxFitW = min HvVmm.wlBridgeMaxW (max 320 (width - 28))
        let maxFitH = min HvVmm.wlBridgeMaxH (max 240 (height - 56))
        let safeW = min (max 64 wlW) maxFitW
        let safeH = min (max 64 wlH) maxFitH
        let wx = max 16 (min (width - safeW - 12) ((width - safeW) / 2))
        let wy = max 12 (min 24 (height - safeH - 44))
        let struct (clientPort, serverPort) = wireWindow wlTitle wx wy true
        let serverPort = gpuMarkLinuxPort serverPort label accent
        if not (gpuPortAvailable clientPort) then
            hvWaylandBridgeOpenFailed id
            None
        else
            let pid = hvWaylandWindowSpawn true clientPort id wx wy safeW safeH
            if int64 pid <> 0L then
                putS "[DESKTOP-HOME] attached real Wayland window title="; putS wlTitle; putS " origin="; putd wx; putS ","; putd wy; putS " "; putd safeW; putS "x"; putd safeH; nl ()
                Some serverPort
            else
                gpuClosePort clientPort
                gpuCloseServerPorts [| serverPort |]
                hvWaylandBridgeOpenFailed id
                None
    | None -> None

let private desktopRun (args: HomeArgs) =
    bufCapStrict ()
    // Before any slow work: without memory for it, the lane must close unused.
    let machineWindows = MachineWindows.openReceiver args.MachineWindows
    let inheritedFonts =
        if args.FontPack <> noFrozenBuf && bufFrozenTake args.FontPack then args.FontPack
        else noFrozenBuf
    DesktopArt.take args.Art
    let fontPack = loadHomeFiles inheritedFonts args.FontFw
    let uiFonts = loadUiFonts fontPack
    if uiFonts.IsNone then putS "[DESKTOP-HOME] panel fallback=Noto Sans bitmap\n"
    let desktopSlot : AppHost1.CompositSlot =
        { SlotId = "desktop-composit"
          OwnerShell = "DesktopHome"
          Width = args.Width
          Height = args.Height
          ArgCode = AppHost1.SlotArgDesktop }
    let appHost = AppHost1.fromAppManager "desktop-home" desktopSlot args.AppMgr
    if not (appHost.WatchCatalog 0) then putS "[DESKTOP-HOME] catalog unavailable\n"
    let mutable items = appHost.ListApps ()
    let findManifestIndex (manifests: AppHost1.AppManifest[]) (id: string) : int =
        let mutable found = -1
        let mutable i = 0
        while found < 0 && i < manifests.Length do
            if manifests.[i].AppId = id then found <- i
            i <- i + 1
        found
    let manifestBadge (m: AppHost1.AppManifest) : string =
        panelBadge { Id = m.AppId; Label = m.Label; Badge = m.Badge; DefaultW = m.DefaultW; DefaultH = m.DefaultH; WindowFactory = m.WindowFactory }
    // A factory client owns several windows, so its label must not steer focus
    // to any one of them. An activate-only item has no window under its label.
    // An empty title makes the compositor always open.
    let focusTitle (info: AppHost1.AppManifest) =
        if info.WindowFactory || appHost.IsActivationOnly info.AppId then "" else info.Label
    let mutable menuItems = Array.init items.Length (fun i -> (items.[i].Label, manifestBadge items.[i]))
    let launchWithArg (idx: int) (argCode: int) : GpuServerPort option =
        if idx < 0 || idx >= items.Length then None
        elif appHost.IsActivationOnly items.[idx].AppId then
            // The provider opens any window itself.
            appHost.QueueActivate items.[idx].AppId 0 |> ignore
            None
        else
            let info = items.[idx]
            let native = info.AppId = "native-app"
            let struct (ox, oy) =
                if native || info.AppId = "machines" then struct ((args.Width - info.DefaultW) / 2, (args.Height - info.DefaultH) / 2)
                else windowOrigin info.AppId
            let title =
                if info.AppId = "logs" && argCode = NetworkApp.WifiLogArg then "Logs - Wi-Fi"
                elif info.AppId = "logs" && argCode = CrashLogArg then "Logs - Crash"
                else info.Label
            // Provider metadata selects the grant, never a title, badge or ID.
            let struct (clientPort, serverPort) =
                if info.WindowFactory then wireWindowFactory title ox oy true
                else wireWindow title ox oy true
            if not (gpuPortAvailable clientPort) then None
            else
                match appHost.QueueLaunch info.AppId desktopSlot clientPort info.DefaultW info.DefaultH argCode with
                | Ok _ ->
                    // Only the trusted adapter hosts (NativeWindowHost and, for
                    // pkg-notes, PkgAppHost) see the native client lane. An
                    // app-supplied title cannot opt another surface into this path.
                    Some { serverPort with CanPresentCandidates = native || info.AppId = "pkg-notes" }
                | Error _ ->
                    gpuCloseServerPorts [| serverPort |]
                    None
    let launchOne idx = launchWithArg idx 0
    // The panel takes its layout from the active theme.
    gpuApplyTheme args.ThemeName |> ignore
    let panel = OsPanel.create args.Width args.Height args.WallClock uiFonts args.RecTrigger menuItems
    panel.CrashNotice <- LogReader.bootId LogReader.crash <> 0L
    if args.PowerAction.IsSome then OsPanel.enablePower panel
    match args.Updates with
    | Some lane ->
        OsPanel.enableUpdates panel (SystemUpdates.send lane)
        match panel.UpdatePanel with
        | Some updates -> SystemUpdates.configure updates args.UpdateFlags (fun line -> putS (line + "\n"))
        | None -> ()
        putS "[UPDATES] panel enrolled\n"
    | None -> ()
    let wifiRing = WifiMgr.subscribe ()
    let bridgeRing = ringCreate 4
    hvWaylandBridgeWatch bridgeRing
    let catalogChanged n =
        if appHost.ReceiveCatalog n then
            items <- appHost.ListApps ()
            menuItems <- Array.init items.Length (fun i -> (items.[i].Label, manifestBadge items.[i]))
            OsPanel.setItems panel menuItems
            match panel.UpdatePanel with
            | Some updates when items.Length > 0 -> SystemUpdates.catalogReady updates
            | _ -> ()
        None
    let updatesReplied len : GpuServerPort option =
        match args.Updates, panel.UpdatePanel with
        | Some lane, Some updates ->
            match SystemUpdates.readReply lane len with
            | Some reply -> SystemUpdates.replied updates reply
            | None ->
                // The next tick sees the closed lane.
                putS "[UPDATES] invalid reply\n"
                SystemUpdates.closeClient lane
        | _ -> ()
        None
    // A child inherits its parent's per-process heap values. Keep the updates
    // popup's elements and fonts out of the Wayland window's small heap, and
    // always the wallpaper and the compositor behind the appearance callback.
    let openWayland () =
        Composit.Shell.Services.withoutDesktop (fun () ->
            if args.Updates.IsSome then Wisp.Host.withoutDesktop (openWaylandWindow args.Width args.Height)
            else openWaylandWindow args.Width args.Height ())
    let requested packed =
        let idx = (packed >>> 16) &&& 0xFFFF
        if idx >= 0 && idx < items.Length then
            putS "[DESKTOP-HOME] dynamic launch "; putS items.[idx].AppId; nl ()
            launchWithArg idx (packed &&& 0xFFFF)
        else None
    let machineWindowWake : Event * (int -> GpuServerPort option) =
        match machineWindows with
        | Some receiver -> (endpointRecvEvent args.MachineWindows, MachineWindows.receive receiver)
        | None -> (Never, fun _ -> None)
    putS "[PANEL] userland OS panel enabled\n"
    // Pointer and keyboard activation share this mapping.
    let panelAction (action: OsPanel.Action) : HostedOverlayAction =
        match action with
        | OsPanel.NoAction -> OverlayNone
        | OsPanel.FocusWindow sid -> OverlayFocusWindow sid
        | OsPanel.SelectSource id -> OverlaySelectSource id
        | OsPanel.SwitchWorkspace workspace -> OverlaySwitchWorkspace workspace
        | OsPanel.ViewCrash ->
            // Always open the crash source, regardless of existing window titles.
            OverlayFocusOrOpen(
                "",
                (fun () -> ()),
                (fun () ->
                    let res = launchWithArg (findManifestIndex items "logs") CrashLogArg
                    if res.IsSome then panel.CrashNotice <- false
                    res))
        | OsPanel.OpenNetwork ->
            let netIdx = findManifestIndex items "network"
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
                    (if idx < items.Length then focusTitle items.[idx] else ""),
                    (fun () ->
                        if idx < items.Length && items.[idx].AppId = "browser" then
                            appHost.QueueActivate "browser" 1 |> ignore),
                    (fun () ->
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
        | OsPanel.PowerCommand act ->
            match args.PowerAction with
            | Some runPower -> runPower act
            | None -> ()
            OverlayNone
    let overlay: HostedOverlay =
        { TopInset = fun () -> OsPanel.reservedTop panel
          PopupBounds = fun () -> OsPanel.popupBounds panel
          Blit = fun fb stride cx0 cy0 cx1 cy1 ->
              OsPanel.blit panel fb stride cx0 cy0 cx1 cy1
              match panel.UpdatePanel with
              | Some updates when panel.BarFrame.IsSome && cx0 < cx1 && cy0 < cy1 && cy0 < OsPanel.reservedTop panel && cy1 > 0 ->
                  SystemUpdates.painted updates
              | _ -> ()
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
              match args.Updates, panel.UpdatePanel with
              | Some lane, Some updates -> SystemUpdates.tick updates (SystemUpdates.connected lane)
              | _ -> ()
              OsPanel.tick panel || panel.Dirty
          IsAnimating = fun () -> OsPanel.isAnimating panel
          OnBoot = fun () ->
              let first =
                  if args.InitialProfile = "desktop" then None
                  elif args.InitialProfile = "" then launchOne 0
                  else
                      let index = findManifestIndex items args.InitialProfile
                      if index < 0 then putS "[DESKTOP-HOME] unknown initial profile\n"
                      launchOne index
              if args.AutoOpenStore then
                  putS "[DESKTOP-HOME] auto-open app-store\n"
                  [| first; launchOne (findManifestIndex items "app-store") |]
              else [| first |]
          MachineRenders = args.MachineRenders
          Wakes =
              let wakes =
                  [| (appHost.RespEvent (), catalogChanged)
                     machineWindowWake
                     ((if args.PendingLaunchRing = 0 then Never else Recv args.PendingLaunchRing), requested)
                     (WifiMgr.changeEvent wifiRing, fun _ -> None)
                     ((if bridgeRing = 0 then Never else Recv bridgeRing), fun _ -> openWayland ()) |]
              match args.Updates with
              | Some lane -> Array.append wakes [| (endpointRecvEvent lane.Reply, updatesReplied) |]
              | None -> wakes }
    putS "[DESKTOP-HOME] ready host="; putS appHost.HostId; putS " raw_storage_leak=0\n"
    gpuHostedDesktop args.Display args.Width args.Height false uiFonts args.ThemeName overlay args.Scene
    DesktopArt.release ()
    hvWaylandBridgeWatch 0
    if bridgeRing <> 0 then ringFree bridgeRing
    WifiMgr.unsubscribe wifiRing
    Option.iter SystemUpdates.dispose panel.UpdatePanel
    Option.iter SystemUpdates.closeClient args.Updates
    Option.iter MachineWindows.closeReceiver machineWindows
    appHost.Close ()

let start (env: BootEnv) : ProcIdentity =
    // Wire DesktopHome's initial AppManager/1 lane; all child lanes are minted
    // dynamically on launch by profiles-provider via AppManager.mintClient.
    let browserNavRing = ringCreate 8
    let pendingLaunchRing = ringCreate 8
    let autoOpenStore = fwcfgFind "opt/fsc/auto-open-store" <> 0
    let initialProfile = PalProbe.readFwStringTrimmed "opt/fsc/start-profile" 63
    let allProfiles = profilesForBoot env.Width env.Height
    let traceInput = PalProbe.readFwStringTrimmed "opt/rbt-os/ime-trace" 1 = "1"
    let media = RunnerMenu.load ()
    let notes = readNotes media
    let game = NtGameGrant.boot ()
    let struct (deskC, deskL) = AppManager.wireDynamicLane 0L<procidentity> allProfiles
    // One private lane from the provider to the root desktop. If it cannot be
    // created, the moves below fail and so does the spawn.
    let struct (_, windowsTx, windowsRx) = endpointCreate 128
    // Not an AppManager profile: one private lane from the provider to the
    // root desktop, and only on an enrolled machine.
    let enrolled = PackageDeployment.enrolled ()
    let updatesC, updatesL =
        match (if enrolled then SystemUpdates.wire () else None) with
        | Some (client, server) -> Some client, Some server
        | None -> None, None
    // Host fixture controls, read only on an enrolled machine.
    let updateFlags =
        if updatesC.IsNone then 0
        else
            let flag name bit = if PalProbe.readFwStringTrimmed name 1 = "1" then bit else 0
            flag "opt/fsc/boot-update" SystemUpdates.FlagUpdate
            ||| flag "opt/fsc/boot-rollback" SystemUpdates.FlagRollback
            ||| flag "opt/fsc/boot-no-confirm" SystemUpdates.FlagNoConfirm

    let providerAbort child =
        endpointAbort child
        if env.BrowserCa <> noFrozenBuf then bufFrozenReclaim env.BrowserCa child
        if env.FontPack <> noFrozenBuf then bufFrozenReclaim env.FontPack child
        if env.VmImage <> noFrozenBuf then bufFrozenReclaim env.VmImage child
        MachinesVm.reclaim env.Vm child
        if env.SeedPackage <> noFrozenBuf then bufFrozenReclaim env.SeedPackage child
        if env.DotnetAppElf <> noFrozenBuf then bufFrozenReclaim env.DotnetAppElf child
        if env.DotnetAppPkg <> noFrozenBuf then bufFrozenReclaim env.DotnetAppPkg child
        RunnerMenu.reclaim media child

    // On an enrolled machine each GC semispace must hold the incoming, decoded,
    // and verified copies of an 8 MiB compositor at once, plus provider state.
    let providerHeap = if enrolled then 134217728L<bytes> else 33554432L<bytes>
    let providerId =
        spawnWithWiring "profiles-provider" 0 (heapSize providerHeap) 524288L<bytes>
            (fun child ->
                let movedDeskL = AppManager.moveLane deskL child
                let movedWindows = endpointMoveSend windowsTx child false
                let movedUpdates = updatesL |> Option.map (fun lane -> SystemUpdates.moveServer lane child)
                // Optional: if the move fails, the provider starts without the lane.
                let movedRender =
                    if int64 env.RenderInstall = 0L then env.RenderInstall
                    else endpointMoveSend env.RenderInstall child false
                let sharesOk =
                    (env.BrowserCa = noFrozenBuf || bufFrozenShare env.BrowserCa child) &&
                    (env.FontPack = noFrozenBuf || bufFrozenShare env.FontPack child) &&
                    (env.VmImage = noFrozenBuf || bufFrozenShare env.VmImage child) &&
                    (env.SeedPackage = noFrozenBuf || bufFrozenShare env.SeedPackage child) &&
                    (env.DotnetAppElf = noFrozenBuf || bufFrozenShare env.DotnetAppElf child) &&
                    (env.DotnetAppPkg = noFrozenBuf || bufFrozenShare env.DotnetAppPkg child) &&
                    RunnerMenu.share media child
                let movedFontFw = fwMovePort env.FontFwApps child false
                let movedWeb = netMoveWebFactory env.NetFactory child false
                if not (AppManager.laneValid movedDeskL && int64 movedWindows <> 0L && sharesOk && netWebFactoryValid movedWeb && Option.isSome movedFontFw) then None
                else
                    // None if the child cannot be given the plan: no VM authority.
                    let boundVm = MachinesVm.bind env.Vm child
                    // A failed bind may leave a partial share; a bound child is
                    // reclaimed only by providerAbort.
                    if env.Vm.IsSome && boundVm.IsNone then MachinesVm.reclaim env.Vm child
                    Some { Gate = env.Gate
                           Width = env.Width
                           Height = env.Height
                           RendersMachines = env.MachineRenders.IsSome
                           WallClock = env.WallClock
                           NetFactory = movedWeb
                           BrowserCa = env.BrowserCa
                           FontPack = env.FontPack
                           FontFw = movedFontFw.Value
                           VmImage = env.VmImage
                           Vm = boundVm
                           SeedPackage = env.SeedPackage
                           DotnetAppElf = env.DotnetAppElf
                           DotnetAppPkg = env.DotnetAppPkg
                           DotnetAppTitle = env.DotnetAppTitle
                           RboMinter = env.RboMinter
                           ContainersCfg = ContainersSvc.defaultConfig
                           SshCfg = env.SshCfg
                           BrowserNavRing = browserNavRing
                           PendingLaunchRing = pendingLaunchRing
                           SystemLinuxTriggerRing = env.SystemLinuxTriggerRing
                           InitialUrl = env.InitialUrl
                           Profiles = allProfiles
                           Media = media
                           Game = game
                           Notes = notes
                           TraceInput = traceInput
                           InitialLanes = [| movedDeskL |]
                           MachineWindows = movedWindows
                           Updates = movedUpdates
                           RenderInstall = movedRender })
            providerRun providerAbort
    // The provider now holds its own references, or the spawn failed.
    RunnerMenu.release media
    MachinesVm.release env.Vm
    // Closes the lane if its move or the spawn failed. After a successful move
    // this token is stale and the close does nothing.
    if int64 env.RenderInstall <> 0L then endpointCloseSend env.RenderInstall |> ignore

    if int64 providerId = 0L then
        gpuClosePort env.Display
        Option.iter Render.close env.Scene
        Option.iter Render.closeFactory env.MachineRenders
        if fwPortValid env.FontFwHome then fwClosePort env.FontFwHome
        if fwPortValid env.FontFwApps then fwClosePort env.FontFwApps
        AppManager.closeClient deskC
        endpointCloseSend windowsTx |> ignore
        endpointCloseRecv windowsRx |> ignore
        Option.iter SystemUpdates.closeClient updatesC
        Option.iter SystemUpdates.closeServer updatesL
        putS "[DESKTOP-HOME] FAIL profiles-provider spawn\n"
        0L<procidentity>
    else
        let homeAbort child =
            endpointAbort child
            if env.FontPack <> noFrozenBuf then bufFrozenReclaim env.FontPack child
            DesktopArt.reclaim env.Art child
        let homeId =
            spawnWithWiring "desktop-home" 0 (gpuLiveDesktopHeap 0L env.Width env.Height) 524288L<bytes>
                (fun child ->
                    let boundDisplay = gpuMovePort env.Display child
                    let movedDeskC = AppManager.moveClient { deskC with Provider = providerId } child
                    let fontOk = env.FontPack = noFrozenBuf || bufFrozenShare env.FontPack child
                    let art = DesktopArt.share env.Art child
                    let movedFontFw = fwMovePort env.FontFwHome child false
                    let movedWindows = endpointMoveRecv windowsRx child false
                    let movedUpdates = updatesC |> Option.map (fun lane -> SystemUpdates.moveClient lane child)
                    // Optional: without the lane the desktop composes on the CPU.
                    let movedScene = Option.bind (Render.move child false) env.Scene
                    // Not optional once offered: the provider already counts on it,
                    // and would grant machines a role that nobody serves.
                    let movedRenders = Option.bind (Render.moveFactory child false) env.MachineRenders
                    let rendersOk = env.MachineRenders.IsNone || movedRenders.IsSome
                    if not (gpuPortAvailable boundDisplay && AppManager.clientAvailable movedDeskC && int64 movedWindows <> 0L && fontOk && Option.isSome movedFontFw && rendersOk) then None
                    else
                        Some { Display = boundDisplay
                               Width = env.Width
                               Height = env.Height
                               ThemeName = env.ThemeName
                               WallClock = env.WallClock
                               RecTrigger = env.RecTrigger
                               PendingLaunchRing = pendingLaunchRing
                               AutoOpenStore = autoOpenStore
                               InitialProfile = initialProfile
                               FontPack = env.FontPack
                               Art = art
                               FontFw = movedFontFw.Value
                               AppMgr = movedDeskC
                               MachineWindows = movedWindows
                               Updates = movedUpdates
                               UpdateFlags = updateFlags
                               Scene = movedScene
                               MachineRenders = movedRenders
                               PowerAction = env.PowerAction })
                desktopRun homeAbort
        // As for RenderInstall: this closes only what did not move.
        Option.iter Render.close env.Scene
        Option.iter Render.closeFactory env.MachineRenders
        if int64 homeId = 0L then
            gpuClosePort env.Display
            if fwPortValid env.FontFwHome then fwClosePort env.FontFwHome
            AppManager.closeClient deskC
            endpointCloseRecv windowsRx |> ignore
            Option.iter SystemUpdates.closeClient updatesC
            putS "[DESKTOP-HOME] FAIL desktop-home spawn\n"
        homeId
