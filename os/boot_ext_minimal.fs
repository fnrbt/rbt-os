module BootExt

let startLogExport () = ()
let dualGpu : (struct (GpuPort * GpuServerPort) -> string -> Ring3Gate -> int64 -> FrozenBuf -> unit) option = None
let sshServer : (NetEndpoint -> int64<procidentity>) option = None

// ============================================================================
// Minimal boot extension stubs for pure-OS builds (os/files.txt).
//
// Keeps all core OS boot paths active (SMP/AP, PCI/ACPI/USB/HID/Storage/Net/
// Wi-Fi/Audio/GPU/Fonts/VFS/Packages/BlockPool/HV VMM/PreemptTest/PalProbe)
// while omitting the profile host and stubbing desktop, browser, NT/Win32, recorder,
// and test-probe hooks.
//
// Full desktop/apps/browser/NT/probes wiring lives in os/boot_ext_desktop.fs
// (included in os/files_desktop.txt).
// ============================================================================

type RecPlan = unit
type BrowserAudio = unit
type AudioTestGate = unit
[<Struct>]
type RootApps = { Clients: GpuPort[]; Servers: GpuServerPort[] }

let audioTestGateAbsent : AudioTestGate = ()
let audioTestGates (_enabled: bool) : struct (AudioTestGate * AudioTestGate) = struct ((), ())

let bootClock (_cmos: IoPort) : int64 = 0L
let uacTestStart (_client: AudioClient) (_gate: AudioTestGate) : unit = ()
let hdaTestStart (_client: AudioClient) (_gate: AudioTestGate) : unit = ()
let ndTestBoot (_app: NetEndpoint) (_dummy: NdPort) _restart : unit = ()
let hvNetTestBoot (_vm0: NetEndpoint) (_vm1: NetEndpoint) : unit = ()
let lineTestStart () : unit = ()

let private wifiStart (name: string) (radio: WfRadioResource) (nd: NdPort) (fw: FwPort) route
                      ([<HeapEntry>] driver: WfDriverPorts -> unit) =
    let struct (cc, ct, cr) = endpointCreate 64
    let struct (ec, et, er) = endpointCreate 256
    let struct (sc, st, sr) = endpointCreate 64
    let struct (pc, pt, pr) = endpointCreate 64
    let close () =
        fwClosePort fw
        acpiCloseClient route
        ndClosePort nd
        endpointRevoke cc |> ignore
        endpointRevoke ec |> ignore
        endpointRevoke sc |> ignore
        endpointRevoke pc |> ignore
    if int64 cc = 0L || int64 ec = 0L || int64 sc = 0L || int64 pc = 0L then close ()
    else
        let hs = heapSize 1048576L<bytes>
        let wpa = spawnWithEndpointWiring "wpa" 0 hs 0L<bytes> (fun child ->
            let rx = endpointMoveRecv sr child false
            let tx = endpointMoveSend pt child false
            if int64 rx = 0L || int64 tx = 0L then None else Some (rx, tx)) wpaMain
        let wlan =
            if int64 wpa = 0L then 0L<procidentity>
            else
                spawnWithEndpointWiring "wlan" 0 hs 0L<bytes> (fun child ->
                    let dtx = endpointMoveSend ct child false
                    let drx = endpointMoveRecv er child false
                    let stx = endpointMoveSend st child false
                    let srx = endpointMoveRecv pr child false
                    if int64 dtx = 0L || int64 drx = 0L || int64 stx = 0L || int64 srx = 0L then None
                    else Some { Commands = dtx; Events = drx; Supplicant = stx; SupplicantEvents = srx; Requests = 0L<recvendpoint>; Replies = 0L<sendendpoint> }) wlanMain
        let hw =
            if int64 wlan = 0L then 0L<procidentity>
            else
                spawnWithEndpointWiring name 0 hs 0L<bytes> (fun child ->
                    let rx = endpointMoveRecv cr child false
                    let tx = endpointMoveSend et child false
                    let network = ndMovePort nd child false
                    let firmware = fwMovePort fw child false
                    match firmware, acpiBindClient route child with
                    | Some f, Some routing when int64 rx <> 0L && int64 tx <> 0L && ndPortValid network ->
                        Some { Radio = radio; Routing = routing; Commands = rx; Events = tx; Firmware = f; Network = network }
                    | _ -> None) driver
        if int64 hw = 0L then close ()

let wifiBoot (iwlNet: NdPort) (mtNet: NdPort) (rtwNet: NdPort) (brcmNet: NdPort) (app: NetEndpoint) (iwlFw: FwPort) (mtFw: FwPort) (rtwFw: FwPort) (brcmFw: FwPort) iwlRoute mtRoute rtwRoute brcmRoute : unit =
    let iwl = pciFindIds [| 0x27238086; 0x27258086; 0x51F08086; 0x7AF08086; 0x51F18086; 0x7A708086; 0x54F08086; 0x7F708086
                            0x24F38086; 0x24F48086; 0x24FD8086 |] 0
    let mt = pciFindId 0x14C3 0x0616 0
    let rtw = pciFindIds [| 0xB82210EC |] 0
    let brcm = pciFindIds [| 0x43BA14E4; 0x43BB14E4; 0x43BC14E4 |] 0
    if iwl >= 0 && ndPortValid iwlNet then wifiStart "iwl" (wifiResource iwl) iwlNet iwlFw iwlRoute iwlMain
    else fwClosePort iwlFw; ndClosePort iwlNet; acpiCloseClient iwlRoute
    if mt >= 0 && ndPortValid mtNet then wifiStart "mt7922" (wifiResource mt) mtNet mtFw mtRoute mtMain
    else fwClosePort mtFw; ndClosePort mtNet; acpiCloseClient mtRoute
    if rtw >= 0 && ndPortValid rtwNet then wifiStart "rtw88" (wifiResourceBar rtw 2) rtwNet rtwFw rtwRoute rtw88Main
    else fwClosePort rtwFw; ndClosePort rtwNet; acpiCloseClient rtwRoute
    if brcm >= 0 && ndPortValid brcmNet then wifiStart "brcmfmac" (wifiResource brcm) brcmNet brcmFw brcmRoute brcmfmacMain
    else fwClosePort brcmFw; ndClosePort brcmNet; acpiCloseClient brcmRoute
    netCloseEndpoint app

let recPrepare () : RecPlan = ()
let recCaptureServer (_plan: RecPlan) : CaptureServerPorts option = None
let recBoot (_plan: RecPlan) (_vfsOut: int) : int = 0

let wireRootApps (_enabled: bool) : RootApps = { Clients = [||]; Servers = [||] }
let renderEnvironment () : CapRpc.Worker option = None
let startRenderWorker (_gate: Ring3Gate) (_count: int) : Render.Port[] = [||]
let renderEnrolled () : bool = false
let startInstalledRender (_gate: Ring3Gate)
    : struct (SendEndpoint * Render.Port option * Render.Port option * Render.Factory option) =
    struct (0L<sendendpoint>, None, None, None)
let readRenderScene () : byte[] = Array.zeroCreate<byte> 0
let webAudioGrant (_client: AudioClient) : BrowserAudio option = None

let componentStart (_gate: Ring3Gate) : unit = ()
let readBrowserImage () : FrozenBuf = noFrozenBuf
let readDecoderImage () : FrozenBuf = noFrozenBuf
let readBrowserCa () : FrozenBuf = noFrozenBuf
let readVmLiveImage () : FrozenBuf = noFrozenBuf
let mediaBootProbe (_gate: Ring3Gate) (_decoder: FrozenBuf) : unit = ()
let userProcessProbe (_gate: Ring3Gate) : unit = ()
// This profile has no environment providers, so it refuses every native grant.
let nativeDevice (_exchange: Wire.Frame -> Wire.Frame option) : bool = false
let nativeGeneration (_gate: Ring3Gate) (_transport: Wire.Transport) : bool = false
let nativeCpu (_gate: Ring3Gate) : bool = false
let nativeBlock (_role: Environment.Role) (_port: Wire.Channel<unit>) : bool = false
let nativeDesktop (_gate: Ring3Gate) (_window: Wire.Channel<unit>) (_storage: Wire.Channel<unit> option) (_generation: Wire.Transport option) (_render: Wire.Channel<unit> option) : bool = false
let nativeDesktopHeap () : HeapSize = heapSize 33554432L<bytes>
let vmProbe (_gate: Ring3Gate) : unit = ()
let capBench (_gate: Ring3Gate) : unit = ()
let ntCapProbe () : unit = ()
let pkgLoaderProbe (_minter: RboMinter) : unit = ()
let dinahShellProbe () : unit = ()
let dinahRboProbe : (unit -> unit) option = None
let sshfsProbe () : unit = ()

let startWebAndSsh
    (_vmLiveUrl: bool) (_web: bool) (_rootEnv: bool) (_desktopHome: bool) (_sshTerm: bool)
    (_gate: Ring3Gate) (_wallClock: int64) (_webLane: struct (GpuPort * GpuServerPort))
    (_sshLane: struct (GpuPort * GpuServerPort)) (_netWeb: WebFactory)
    (_browserCa: FrozenBuf) (_fontPack: FrozenBuf) (_vmLiveImage: FrozenBuf) (_browserImage: FrozenBuf) : unit = ()

let startDesktopHome
    (_displayLane: struct (GpuPort * GpuServerPort)) (_themeName: string) (_gate: Ring3Gate)
    (_wallClock: int64) (_netWeb: WebFactory) (_browserCa: FrozenBuf) (_fontPack: FrozenBuf)
    (fontFwHome: FwPort) (fontFwApps: FwPort)
    (_vmLiveImage: FrozenBuf) (_minter: RboMinter) (_recPlan: RecPlan)
    (_systemLinuxTriggerRing: int) (_vmLiveUrl: bool)
    (renderInstall: SendEndpoint) (scene: Render.Port option)
    (machineRenders: Render.Factory option) : unit =
    if int64 renderInstall <> 0L then endpointCloseSend renderInstall |> ignore
    Option.iter Render.close scene
    Option.iter Render.closeFactory machineRenders
    if fwPortValid fontFwHome then fwClosePort fontFwHome
    if fwPortValid fontFwApps then fwClosePort fontFwApps

let bootForeignApp (_gate: Ring3Gate) (_withSurface: bool) (_client: GpuPort) : unit = ()
let startPager (_gate: Ring3Gate) (_media: FrozenBuf) (_size: int<bytes>) (_profile: int) (_left: GpuPort) (_right: GpuPort) (_diskBoot: ((int * int * int) * RecvEndpoint) option) (_clients: GpuPort[]) (_wave: PcmClientPipe option) (_network: WebFactory) (_gamepadInput: struct (RecvEndpoint * int)) : unit = ()
let startNt (_gate: Ring3Gate) (_media: FrozenBuf) (_size: int<bytes>) (_client: FrozenBuf) (_clientSize: int<bytes>) : unit = ()
let startWin (_gate: Ring3Gate) (_left: GpuPort) (_right: GpuPort) (_client: FrozenBuf) (_clientSize: int<bytes>) : unit = ()
let startWinApp (_gate: Ring3Gate) (_port: GpuPort) (_media: FrozenBuf) (_size: int<bytes>) (_epoch: int64<ms>) (_identity: int) : unit = ()

let startHomeOrRootEnv
    (_home: bool) (_directEditor: bool) (_nativeApps: bool) (_rootEnv: bool) (_rootPair: bool)
    (_widget: bool) (_web: bool) (_liveWeb: bool) (_homeLinux: bool) (_storageStarted: int)
    (_appFile: int64) (_initialLane: struct (GpuPort * GpuServerPort)) (_widgetLane: struct (GpuPort * GpuServerPort))
    (_nativeLane: struct (GpuPort * GpuServerPort)) (_webLane: struct (GpuPort * GpuServerPort))
    (_rootApps: RootApps) (_gate: Ring3Gate) (_hvInput: HvBootInput option)
    (_hvDiskLabels: int * int * int) (_hvReceive: RecvEndpoint) (_netGuests: NdPort[])
    (_netWeb: WebFactory) (_browserImage: FrozenBuf) (_decoderImage: FrozenBuf)
    (_browserCa: FrozenBuf) (_browserAudio: BrowserAudio option) (_wallClock: int64)
    (_initialFreePages: int) (_themeName: string) : unit = ()

let ipcBenchBoot (_cpus: int) : unit = ()
let bufRegionTestBoot () : unit = ()
let facetLabBoot () : unit = ()
let appProbeBoot () : unit = ()
let boxProbeBoot () : unit = ()
let readBootDesktopArt () : FrozenBuf[] = [||]
let makeRootlessPrismOverlay (_args: obj) : obj option = None
