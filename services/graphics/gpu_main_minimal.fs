[<AutoOpen>]
module GpuMain

// ============================================================================
// Minimal pure-OS GPU process entry (os/files.txt).
//
// Zero dependency on AppHost, DesktopHost, WebFont, Wisp, Widget, gt_test,
// or render-probe. Full desktop/demo/probe GPU main remains untouched in
// services/graphics/gpu_main.fs (included in os/files_desktop.txt).
// ============================================================================

type GpuPresentation =
    | GpuDemoDesktop
    | GpuCompositorDemo
    | GpuSurfaceProof
    | GpuApplicationDesktop

type GpuBootPorts = { Guest0: GpuPort; Guest1: GpuPort; Linux: GpuPort; Console: GpuPort }

let private gpuBindDetected audio =
    if gpuBackend = 2 then
        let gen = IntelScanout.generation gpuPciDid
        if gen = 12 then mdBind audio else intelBindScanout gen (gtIsGen9Device gpuPciDid)
    elif gpuBackend = 3 then amdGpuBind ()
    elif gpuBackend = 1 then virtioGpuBind ()
    elif gpuBackend = 4 then swGpuBind ()

let private gpuDetectAndBind (root: DisplayRoot) audio =
    for bdf in root.Shared do
        if gpuReady = 0 then gpuTryBindIvshmemFakeAt (bdfBus bdf) (bdfDev bdf) (bdfFn bdf) |> ignore
    for display in root.Displays do
        let bdf = display.Bdf
        if gpuReady = 0 then gpuTryBindDisplayFakeAt (bdfBus bdf) (bdfDev bdf) (bdfFn bdf) |> ignore
    if gpuReady = 0 then
        gopReadInfo root.Gop
        gpuDetect root.Displays
        gpuBindDetected audio


let private gpuMain (root, capture, ports, inputs, consoleOutput, audioPort, firmware, presentation, themeName) =
    let audio = displayAudioState audioPort
    putS "[GPU-P] detect + bind in the GPU proc\n"
    gpuYieldOff <- 1
    gpuDetectAndBind root audio
    if gpuReady = 1 then
        gpuReportScanout root.Gop
        gpuScanAddr <- gpuFbK ()
        gpuScanStride <- gpuFbStride
        gpuScanW <- gpuFbWidth
        gpuScanH <- gpuFbHeight
        let applications = presentation = GpuApplicationDesktop
        if not applications then gfxDemoScene ()
        let renderer = gtStart firmware false 0
        fwClosePort firmware
        gpuPresentStart renderer
        gpuYieldOff <- 0
        gpuSliceT0 <- int64 (cycles ())
        gpuProc capture ports inputs consoleOutput renderer audio applications () themeName
    else
        gpuYieldOff <- 0
        putS "[GPU-P] no display\n"
        fwClosePort firmware
        gpuCloseServerPorts ports
        Option.iter captureClosePorts capture

// This profile has no render worker, so it never asks for lanes.
let gpuStart (inputs: RecvEndpoint list) (consoleOutput: SendEndpoint) capture (audioPort: DisplayAudioPort) firmware guestGrant guest0 guest1 mixed presentation (_startWorker: int -> Render.Port[]) (_readScene: unit -> byte[]) _renderEnv _appFile (extra: GpuServerPort[]) _uiRegFont _uiBoldFont _uiWm2TitleFont _uiMenuFont (themeName: string) =
    let root = gpuDisplayRoot ()
    let applications = presentation = GpuApplicationDesktop
    let struct (guestA, guestInA) =
        if mixed then wireGraphics guestGrant "ReactOS 1" (-72) (-48) guest0
        else wireGraphics guestGrant (if applications then "Application 1" else "") 0 0 guest0
    let struct (guestB, guestInB) =
        if mixed then wireGraphics guestGrant "ReactOS 2" 984 (-48) guest1
        else wireGraphics guestGrant (if applications then "Application 2" else "") 448 72 guest1
    let struct (linux, linuxIn) = wireWindow "Linux VM" 560 448 mixed
    let struct (console, consoleIn) = wireGraphics Presentation.Grant.Display "" 0 0 (presentation <> GpuSurfaceProof)
    let ports = [| guestInA; guestInB; consoleIn; linuxIn |]
    let ports = if extra.Length = 0 then ports else Array.append ports extra
    let wire owner =
        let moved = Array.zeroCreate<GpuServerPort> ports.Length
        let mutable wired = true
        for i = 0 to ports.Length - 1 do
            let port = gpuMoveServerPort ports.[i] owner
            moved.[i] <- port
            if not (gpuServerPortMoved ports.[i] port) then wired <- false
        let keys = List.map (fun rx -> inputMoveRecv rx owner) inputs
        let keyOut = inputMoveSend consoleOutput owner
        let audio = if audioPort.Send = 0L<sendendpoint> then displayAudioAbsent else displayAudioMove audioPort owner
        let captured = Option.map (fun p -> captureMoveServer p owner) capture
        match fwMovePort firmware owner true with
        | Some fw when wired ->
            Some (root, captured, moved, keys, keyOut, audio, fw, presentation, themeName)
        | _ -> None
    let pid = spawnWithEndpointWiring "gpu" 0 (heapSize 33554432L<bytes>) 524288L<bytes> wire gpuMain
    putS "[GPU] pid="
    putd (int (procIdentityPid pid))
    nl ()
    if pid = 0L<procidentity> then
        gpuCloseServerPorts ports
        gpuClosePort guestA
        gpuClosePort guestB
        gpuClosePort linux
        gpuClosePort console
        kernelPanic "GPU endpoint wiring"
    { Guest0 = guestA; Guest1 = guestB; Linux = linux; Console = console }

let gpuStartWithOverlay (_overlayFactory: 'T option) (_desktopArt: FrozenBuf[]) (inputs: RecvEndpoint list) (consoleOutput: SendEndpoint) capture (audioPort: DisplayAudioPort) firmware guestGrant guest0 guest1 mixed presentation (startWorker: int -> Render.Port[]) (readScene: unit -> byte[]) renderEnv appFile (extra: GpuServerPort[]) uiRegFont uiBoldFont uiWm2TitleFont uiMenuFont (themeName: string) =
    gpuStart inputs consoleOutput capture audioPort firmware guestGrant guest0 guest1 mixed presentation startWorker readScene renderEnv appFile extra uiRegFont uiBoldFont uiWm2TitleFont uiMenuFont themeName

let gpuPanicFlush () =
    if gpuReady = 1 && gpuBackend = 1 then
        vgpuPanicPresent ()
