module DemoV3

// ============================================================================
// Pure-F# In-Guest Dinah v4 Choreography — TRUE ZERO-COPY HOST D-BUS RECORDING!
//
// ZERO GpuCapture, ZERO vgpuCaptureScanout (0 TRANSFER_FROM_HOST_3D readbacks!),
// ZERO CPU bgraToNv12, ZERO VirtioFs pixel streaming, ZERO Python, ZERO -vnc, ZERO -qmp!
//
//   - Drives real native RBT-OS input (`inputSend` on `gpuDesktopInputs`) across
//     the Prism desktop, Spine rootless Android windows, and clean VM revocation.
//   - Signals the host pure-F# zero-copy QEMU D-Bus `Video/1` recorder via crisp
//     serial markers (`[DINAH-V4] REC_STATE=RECORD|PAUSE|STOP`) so cold Android
//     boot time is excluded with zero pixel transfer overhead!
// ============================================================================

[<Literal>]
let private DEMO_W = 1280
[<Literal>]
let private DEMO_H = 800

type DemoV3Plan =
    { InputTx: SendEndpoint
      InputRx: RecvEndpoint }

// ---- Native In-Guest Input Helpers (ZERO QMP!) ------------------------------

let private sleepMs (ms: int) : unit =
    if ms > 0 then syncUntil Never (deadlineInMs (int64 ms * 1L<ms>)) |> ignore

let private moveAbs (tx: SendEndpoint) (x: int) (y: int) : unit =
    let ax = max 0 (min 32767 ((x * 32767) / (DEMO_W - 1)))
    let ay = max 0 (min 32767 ((y * 32767) / (DEMO_H - 1)))
    inputSend tx Input.INPUT_ABS 0 Input.ABS_X ax
    inputSend tx Input.INPUT_ABS 0 Input.ABS_Y ay
    inputSend tx Input.INPUT_SYN 0 0 0

let private setBtn (tx: SendEndpoint) (pressed: bool) : unit =
    inputSend tx Input.INPUT_BTN 0 0 (if pressed then 1 else 0)
    inputSend tx Input.INPUT_SYN 0 0 0

let private keyDown (tx: SendEndpoint) (usage: int) : unit =
    inputSend tx Input.INPUT_KEY 0 usage 1
    inputSend tx Input.INPUT_SYN 0 0 0

let private keyUp (tx: SendEndpoint) (usage: int) : unit =
    inputSend tx Input.INPUT_KEY 0 usage 0
    inputSend tx Input.INPUT_SYN 0 0 0

let private sendHidKey (tx: SendEndpoint) (usage: int) : unit =
    keyDown tx usage
    sleepMs 25
    keyUp tx usage
    sleepMs 25

let private hidOfAscii (c: char) : int =
    if c >= 'a' && c <= 'z' then 4 + (int c - int 'a')
    elif c >= 'A' && c <= 'Z' then 4 + (int c - int 'A')
    elif c >= '1' && c <= '9' then 30 + (int c - int '1')
    elif c = '0' then 39
    elif c = '\n' then 40
    elif c = ' ' then 44
    else 0

let private typeAscii (tx: SendEndpoint) (s: string) : unit =
    for i = 0 to s.Length - 1 do
        let u = hidOfAscii s.[i]
        if u > 0 then sendHidKey tx u

// ---- In-Guest Pure-F# Dinah v4 Choreography Driver --------------------------

let private scriptProc (inputTx: SendEndpoint) =
    bufCapStrict ()
    let mutable curX = 640
    let mutable curY = 400

    let smoothMove (x1: int) (y1: int) (steps: int) (stepMs: int) =
        let x0 = curX
        let y0 = curY
        for i = 1 to steps do
            let x = x0 + ((x1 - x0) * i) / steps
            let y = y0 + ((y1 - y0) * i) / steps
            moveAbs inputTx x y
            sleepMs stepMs
        curX <- x1; curY <- y1

    let clickAt (x: int) (y: int) (pauseMs: int) =
        smoothMove x y 8 14
        sleepMs 35
        setBtn inputTx true
        sleepMs 55
        setBtn inputTx false
        sleepMs pauseMs

    let dragFromTo (x0: int) (y0: int) (x1: int) (y1: int) (steps: int) (stepMs: int) (pauseMs: int) =
        smoothMove x0 y0 6 14
        sleepMs 35
        setBtn inputTx true
        sleepMs 30
        for i = 1 to steps do
            let x = x0 + ((x1 - x0) * i) / steps
            let y = y0 + ((y1 - y0) * i) / steps
            moveAbs inputTx x y
            sleepMs stepMs
        setBtn inputTx false
        curX <- x1; curY <- y1
        sleepMs pauseMs

    let waitFor (cond: unit -> bool) (timeoutMs: int) : bool =
        let dl = deadlineInMs (int64 timeoutMs * 1L<ms>)
        while not (cond ()) && not (deadlinePassed dl) do
            sleepMs 50
        cond ()

    let activeWinRect () =
        if demoV3LastWinW > 100 && demoV3LastWinH > 100 then
            demoV3LastWinX, demoV3LastWinY, demoV3LastWinW, demoV3LastWinH
        elif demoV3AndroidWinCount >= 2 && demoV3Win1W > 0 then
            demoV3Win1X, demoV3Win1Y, demoV3Win1W, demoV3Win1H
        else
            demoV3Win0X, demoV3Win0Y, demoV3Win0W, demoV3Win0H

    putS "[DINAH-V4] waiting for Home 1280x800 (true 0-copy mode, cap_calls=0)...\n"
    waitFor (fun () -> demoV3HomeReady <> 0) 30000 |> ignore
    sleepMs 900

    // === SCENE 0: Crisp RBT-OS Prism Desktop + Spine Launch ===
    putS "[DINAH-V4] scene=0_prism_desktop\n"
    putS "[DINAH-V4] REC_STATE=RECORD\n"
    moveAbs inputTx curX curY
    sleepMs 1800

    // Open Prism menu & launch Waydroid Android 13 via real native input!
    clickAt 48 32 450
    typeAscii inputTx "waydroid\n"
    sleepMs 900

    // Pause host 0-copy recorder during cold Android boot (zero dead wait in MP4!)
    putS "[DINAH-V4] REC_STATE=PAUSE\n"
    // Park cursor cleanly on right margin WHILE PAUSED so we NEVER sweep wl_pointer across a 3D window!
    curX <- 1220; curY <- 420
    moveAbs inputTx curX curY
    putS "[DINAH-V4] paused during Android boot; awaiting V3PHASE=1 + live GPU frames...\n"
    let booted = waitFor (fun () -> hvDemoV3Phase >= 1 && demoV3AndroidFrames >= 3 && demoV3AndroidWinCount >= 1) 240000
    putS "[DINAH-V4] android_live="; putd (if booted then 1 else 0)
    putS " phase="; putd hvDemoV3Phase
    putS " wins="; putd demoV3AndroidWinCount
    putS " frames="; putd demoV3AndroidFrames; nl ()

    if booted then
        // === SCENE 1: Luanti 3D Brisk Flythrough in Rootless Spine Window ===
        putS "[DINAH-V4] scene=1_luanti_3d\n"
        putS "[DINAH-V4] REC_STATE=RECORD\n"
        waitFor (fun () -> hvDemoV3Phase >= 2) 55000 |> ignore

        // === SCENE 2: Organic Maps (Offline Monaco 3D Vector Map) ===
        putS "[DINAH-V4] scene=2_organic_maps wins="; putd demoV3AndroidWinCount; nl ()
        waitFor (fun () -> hvDemoV3Phase >= 3) 55000 |> ignore

        // === SCENE 3: NewPipe Flagship Material UI ===
        putS "[DINAH-V4] scene=3_newpipe wins="; putd demoV3AndroidWinCount; nl ()
        waitFor (fun () -> hvDemoV3Phase >= 4) 55000 |> ignore

        // === SCENE 4: SuperTuxKart 1.5 (GLES 3.0 3D Kart Track) ===
        putS "[DINAH-V4] scene=4_supertuxkart wins="; putd demoV3AndroidWinCount; nl ()
        waitFor (fun () -> hvDemoV3Phase >= 5) 55000 |> ignore

        // === SCENE 5: Clean Spine Window Close & VM Revocation ===
        putS "[DINAH-V4] scene=5_clean_revocation wins="; putd demoV3AndroidWinCount; nl ()
        let cwX, cwY, _, _ = activeWinRect ()
        if cwX > 0 then
            // Click Spine detached vertical left tab close button '×'
            clickAt (max 8 (cwX - 20)) (cwY + 14) 500
        demoV3AndroidRevoke <- 1
        sleepMs 1800
        smoothMove 640 400 10 16
        sleepMs 1400

    putS "[DINAH-V4] REC_STATE=STOP\n"
    sleepMs 500

    // Report comprehensive zero-copy perf telemetry!
    let avgPresentUs = if demoV3PresentCount > 0 then demoV3PresentUsSum / int64 demoV3PresentCount else 0L
    let elapsedUs = max 1L (int64 (nowUs ()) - demoV3FirstFrameUs)
    let androidFps10 = if demoV3FirstFrameUs > 0L then (int64 demoV3AndroidFrames * 10000000L) / elapsedUs else 0L
    putS "[V4-PERF] android_frames="; putd demoV3AndroidFrames
    putS " android_fps="; putd (int (androidFps10 / 10L)); putS "."; putd (int (androidFps10 % 10L))
    putS " avg_present_us="; putd (int avgPresentUs)
    putS " max_present_us="; putd (int demoV3MaxPresentUs)
    putS " cap_calls=0 wire_pixel_bytes=0"
    nl ()
    sleepMs 400
    putS "[DEMO-V4] complete; powering off via ACPI S5\n"
    acpiPoweroff ()

// ---- Boot Wiring (ZERO GpuCapture, ZERO VirtioFs!) --------------------------

let prepare (recorderActive: bool) : DemoV3Plan option =
    if recorderActive || fwcfgFind "opt/fsc/demo-v3" = 0 then None
    else
        let struct (inTx, inRx) = inputOpen ()
        Some { InputTx = inTx; InputRx = inRx }

let captureServer (_plan: DemoV3Plan option) : CaptureServerPorts option =
    None

let boot (plan: DemoV3Plan option) : unit =
    match plan with
    | None -> ()
    | Some p ->
        let scrCpu = if rtOnlineCpus > 1 then 1 else 0
        let id =
            spawnWithEndpointWiring "demo-v4-script" scrCpu (heapSize 4194304L<bytes>) 65536L<bytes>
                (fun pid -> Some (inputMoveSend p.InputTx pid))
                scriptProc
        if int64 id = 0L then kernelPanic "demo-v4 spawn"
