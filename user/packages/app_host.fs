module AppHost

open AppCanvas

let private paintWith (draw: Canvas -> unit) buffer w h =
    let fb = bufAddrPtr buffer
    if kIsNull fb || bufRefs buffer <> 1 then false
    else
        let fill x y width height color =
            let struct (x, y, width, height) = Composit.ScenePolicy.clip 0 0 w h x y width height
            for row = y to y + height - 1 do
                gpuFillSpanK (kAdd fb ((row * w + x) * 4<bytes>)) width color
        let text x y color s = gpuDrawInk fb (w * 4) 0 0 w h x y w s color
        draw { Width = w; Height = h; Fill = fill; Text = text }
        true

let paint (app: App) buffer w h = paintWith app.Paint buffer w h

// ---- What a window shows ----------------------------------------------------

// One trusted prompt in a window of its own.
type private Choice = {
    Chooser: PowerboxChooser.State
    mutable Focused: bool
    // The newest frame is on screen.
    mutable Current: bool
    // The present page has been on screen, if not its newest frame.
    mutable Seen: bool
    // The button is down, or was not yet seen up in this window.
    mutable Held: bool
}

// The editor runs in a session, which may hold a clipboard and a powerbox.
// Refused: no window, or a delegated powerbox which could not be used.
type private Program =
    | Plain of App
    | Native of NativeSession.State
    | Choosing of Choice
    | Refused

// As in NativeSession: typing may run ahead of the screen within a page the user
// has seen, but Enter can consent, so it needs the newest frame.
let private choiceKey (c: Choice) code value mods =
    let consent = code = 28 || code = 96
    if value <> 1 || not c.Focused || not c.Seen || (consent && not c.Current) then false
    else
        let redraw = PowerboxChooser.key c.Chooser code mods
        if redraw then
            c.Current <- false
            if consent then c.Seen <- false
        redraw

// Only a fresh press on the newest frame counts. The chooser must see the button
// up first, as releases are not passed on.
let private choicePointer (c: Choice) x y down =
    let fresh = down && not c.Held
    c.Held <- down
    if not fresh || not c.Focused || not c.Current then false
    else
        PowerboxChooser.pointer c.Chooser x y false |> ignore
        let redraw = PowerboxChooser.pointer c.Chooser x y true
        if redraw then
            c.Current <- false
            c.Seen <- false
        redraw

// Losing focus declines the prompt. A loss before any gain means nothing.
let private choiceFocus (c: Choice) focused =
    if focused = c.Focused then false
    else
        c.Focused <- focused
        if focused then false
        else
            c.Current <- false
            PowerboxChooser.dismiss c.Chooser
            true

let private draw program canvas =
    match program with
    | Plain app -> app.Paint canvas
    | Native session -> NativeSession.paint session canvas
    | Choosing c ->
        c.Current <- false
        PowerboxChooser.paint c.Chooser canvas
    | Refused -> ()

let private resize program =
    match program with
    | Native session -> NativeSession.resize session
    | Choosing c -> c.Current <- false
    | _ -> ()

let private presented program =
    match program with
    | Native session -> NativeSession.presented session
    | Choosing c ->
        c.Current <- true
        c.Seen <- true
    | _ -> ()

let private key program code value mods =
    match program with
    | Plain app -> value <> 0 && app.Key code mods
    | Native session -> NativeSession.key session code value mods
    | Choosing c -> choiceKey c code value mods
    | Refused -> false

let private pointer program x y down =
    match program with
    | Plain app -> app.Pointer x y down
    | Native session -> NativeSession.pointer session x y down
    | Choosing c -> choicePointer c x y down
    | Refused -> false

// A session drops its own held state. Other apps see the button released.
let private focus program focused x y down =
    match program with
    | Plain app -> not focused && down && app.Pointer x y false
    | Native session -> NativeSession.focus session focused
    | Choosing c -> choiceFocus c focused
    | Refused -> false

let private polling program =
    match program with
    | Native session -> NativeSession.polling session
    | _ -> false

let private tick program =
    match program with
    | Native session -> NativeSession.tick session
    | _ -> false

// ---- One window, for an app or the picker -----------------------------------

type private Window = {
    Client: GpuClient
    Index: int // of the app, or -1 for the picker
    mutable Sid: int // or -1
    mutable W: int
    mutable H: int
    mutable Serial: int
    mutable Spare: int
    mutable Shown: int
    mutable Down: bool
    mutable X: int
    mutable Y: int
    mutable Dirty: bool
    mutable Configured: bool
    mutable Submitted: int
    mutable InFlight: bool
}

type private Step =
    | Continue
    | CloseRequested
    | Disconnected
    | Broken

let private newWindow client index : Window =
    { Client = client; Index = index; Sid = -1; W = 0; H = 0; Serial = -1; Spare = 0; Shown = 0
      Down = false; X = 0; Y = 0; Dirty = false; Configured = false; Submitted = -1; InFlight = false }

let private openWindow (window: Window) width height =
    window.Down <- false
    window.Dirty <- false
    window.Configured <- false
    window.Sid <-
        createWindow window.Client width height (COMP_F_OPAQUE ||| COMP_F_DECORATED ||| COMP_F_RESIZABLE) 0 0 false
    window.Sid >= 0

// Idempotent. Destroying drains the frame in flight. If that fails, closing the
// connection reaps the window instead.
let private closeWindow (window: Window) =
    let sid = window.Sid
    window.Sid <- -1
    window.Serial <- -1
    window.Dirty <- false
    window.InFlight <- false
    if sid >= 0 && gpuClientAvailable window.Client && not (gpuDestroyWindow window.Client sid) then
        gpuClose window.Client
    if window.Spare <> 0 then bufRelease window.Spare
    if window.Shown <> 0 then bufRelease window.Shown
    window.Spare <- 0
    window.Shown <- 0

// Surface tokens are not reused, so this also rejects events of an earlier window.
let private owns (window: Window) sid = sid >= 0 && sid = window.Sid

// Handle one result of gpuFrameEvents. A record is always consumed, even if it
// is for no open window.
let private readEvent (window: Window) program n : Step =
    let m = if n > 0 then gpuClientReadEvent window.Client n else 0
    if n = GPU_FRAME_RELEASED || n = NOT_READY then Continue
    elif m <= 0 then (if n = ENDPOINT_CLOSED then Disconnected else Broken)
    else
        let p = msgPayloadK m
        let mutable redraw = false
        let mutable step = Continue
        if n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
            let q = kStruct<CompEvConfigure> p
            if owns window q.Sid && q.Serial > window.Serial then
                window.W <- q.W
                window.H <- q.H
                window.Serial <- q.Serial
                window.Configured <- true
                resize program
                redraw <- true
        elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
            let q = kStruct<CompEvKey> p
            if owns window q.Sid then redraw <- key program q.Code q.Value q.Mods
        elif n = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
            let q = kStruct<CompEvPointer> p
            if owns window q.Sid then
                window.X <- q.X >>> 8
                window.Y <- q.Y >>> 8
                window.Down <- q.Buttons &&& 1 <> 0
                redraw <- pointer program window.X window.Y window.Down
        elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
            let q = kStruct<CompEvFocus> p
            if owns window q.Sid then
                let focused = q.In <> 0
                redraw <- focus program focused window.X window.Y window.Down
                if not focused then window.Down <- false
        elif n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then
            if owns window (kStruct<CompEvClose> p).Sid then step <- CloseRequested
        msgRelease m
        window.Dirty <- window.Dirty || redraw
        step

// Follow the frame in flight and submit the next. False if that failed.
let private refresh (window: Window) program =
    let client = window.Client
    // A request made by the session may itself have drained the release,
    // so follow the queue rather than the event.
    if window.InFlight && gpuClientAvailable client && not (gpuFramePending client) then
        window.InFlight <- false
        // Superseded geometry releases the submission, not the front.
        if bufRefs window.Spare <> 1 then
            let old = window.Shown
            window.Shown <- window.Spare
            window.Spare <- old
            if window.Configured && window.Submitted = window.Serial then
                if window.Index >= 0 then
                    putS "[APPS] ready "; putd window.Index
                else putS "[PICKER] ready"
                putc 32; putd window.W; putc 32; putd window.H; nl ()
                window.Configured <- false
            // Acknowledge only what the user now sees, never a stale view.
            if window.Submitted = window.Serial && not window.Dirty && gpuFrameAccepted client then
                presented program
    // Keep handling input while the compositor reads the submitted
    // buffer. Coalesce changes in the model and paint once on release.
    if window.Dirty && window.Serial >= 0 && not (gpuFramePending client) then
        let w = window.W
        let h = window.H
        let bytes = w * h * 4
        if window.Spare <> 0 && bufLen window.Spare <> bytes then
            bufRelease window.Spare
            window.Spare <- 0
        if window.Spare = 0 then window.Spare <- bufAlloc bytes
        if window.Spare <> 0 && paintWith (draw program) window.Spare w h &&
           gpuQueueFrame client window.Sid window.Serial window.Spare (w * 4) 0 0 0 0 then
            window.Submitted <- window.Serial
            window.InFlight <- true
            window.Dirty <- false
            true
        else false
    else true

// ---- Apps -------------------------------------------------------------------

// Only an absent or denied powerbox leaves the default document. After any
// other failure, nothing else may be opened in its place.
let private openEditor client environment : struct (Program * CapRpc.Value) =
    let target =
        match environment with
        | Some env -> CapRpc.byName env "resolve" (CapRpc.Text "PowerboxHost/1")
        | None -> CapRpc.Error CapRpc.denied
    match target with
    | CapRpc.Error code when code = CapRpc.denied || code = CapRpc.unknown ->
        let session = NativeSession.create None (gpuPaste client)
        let store =
            match environment, NativeSession.legacy session with
            | Some env, Some app -> AppState.attach app 2 env
            | _ -> CapRpc.Empty
        struct (Native session, store)
    | CapRpc.Remote _ | CapRpc.Capability _ ->
        // The host owns the target from here on, even if this fails.
        match PowerboxRpc.host target with
        | VfsScope.Ok host -> struct (Native (NativeSession.create (Some host) (gpuPaste client)), CapRpc.Empty)
        | VfsScope.Err _ ->
            putS "[APPS] FAIL powerbox\n"
            struct (Refused, CapRpc.Empty)
    | other ->
        AppState.close other
        putS "[APPS] FAIL powerbox\n"
        struct (Refused, CapRpc.Empty)

let private openProgram client index pages environment : struct (Program * CapRpc.Value) =
    if index = 2 then openEditor client environment
    else
        let app =
            if index = 0 then ImageApp.create ()
            elif index = 1 then PdfApp.create pages
            else WasmApp.create ()
        let store =
            match environment with
            | Some env -> AppState.attach app index env
            | None -> CapRpc.Empty
        struct (Plain app, store)

let private run (port, index, pages, environment) =
    bufCapStrict ()
    let client = gpuOpen port
    let window = newWindow client index
    let opened = gpuClientAvailable client && openWindow window 480 320
    let struct (program, store) =
        if opened then openProgram client index pages environment else struct (Refused, CapRpc.Empty)
    let events = gpuFrameEvents client
    let mutable running = match program with Refused -> false | _ -> true
    let mutable failed = not running
    let mutable due = deadlineNever
    while running do
        // One absolute deadline spans any number of events, so steady input
        // cannot starve a pending request.
        if not (polling program) then due <- deadlineNever
        elif deadlineIsNever due then due <- deadlineInMs 50L<ms>
        match readEvent window program (syncUntil events due) with
        | Continue -> ()
        | CloseRequested | Disconnected -> running <- false
        | Broken ->
            failed <- true
            running <- false
        if running && deadlinePassed due then
            due <- deadlineNever
            if tick program then window.Dirty <- true
        if running && not (refresh window program) then
            failed <- true
            running <- false
    // Pending requests and delegated objects end while their lanes still exist.
    match program with
    | Native session -> NativeSession.close session
    | _ -> ()
    closeWindow window
    gpuClose client
    AppState.close store
    Option.iter (fun env -> CapRpc.release env |> ignore) environment
    putS (if failed then "[APPS] FAIL " else "[APPS] closed "); putd index; nl ()

// ---- Standalone picker ------------------------------------------------------

/// Shows powerbox prompts for clients without a trusted window of their own. For
/// the trusted host only, which runs the event loop and owns the service. Prompt
/// callbacks may call hidePicker, but not showPicker.
type Picker = private { Window: Window; mutable Program: Program }

/// Takes over a bound port, wired without a clipboard. Shows nothing yet.
let openPicker (port: GpuPort) : Picker option =
    let client = gpuOpen port
    if gpuClientAvailable client then Some { Window = newWindow client -1; Program = Refused }
    else
        gpuClose client
        None

/// Decline any unanswered prompt and remove its window. Idempotent. The
/// connection stays open, unless the window could not be destroyed.
let hidePicker (picker: Picker) : unit =
    // Detach first: declining calls back into the owner.
    let program = picker.Program
    picker.Program <- Refused
    closeWindow picker.Window
    match program with
    | Choosing c -> PowerboxChooser.dismiss c.Chooser
    | _ -> ()

/// Show one prompt in a new window, or decline it if there can be none.
let showPicker (picker: Picker) (prompt: PowerboxService.Prompt) : unit =
    hidePicker picker
    if not (openWindow picker.Window 640 400) then PowerboxService.dismiss prompt
    else
        let sid = picker.Window.Sid
        let chooser = PowerboxChooser.create prompt
        // Listing the first folder may have let the owner hide this window.
        if picker.Window.Sid <> sid then PowerboxChooser.dismiss chooser
        else
            picker.Program <-
                Choosing { Chooser = chooser; Focused = false; Current = false; Seen = false; Held = true }

/// For the owner's loop, with or without a prompt. Pass each result to pickerInput.
let pickerEvent (picker: Picker) : Event =
    if gpuClientAvailable picker.Window.Client then gpuFrameEvents picker.Window.Client
    else Always ENDPOINT_CLOSED

/// False once the graphics connection has ended. The window goes by itself when
/// its prompt is answered or declined.
let pickerInput (picker: Picker) (n: int) : bool =
    let window = picker.Window
    match readEvent window picker.Program n with
    | Continue ->
        // The input may have replaced the program, so read it again.
        let finished =
            match picker.Program with
            | Choosing c -> PowerboxChooser.finished c.Chooser
            | _ -> false
        if finished || not (refresh window picker.Program) then hidePicker picker
    | CloseRequested -> hidePicker picker
    | Disconnected | Broken ->
        // Closing the connection reaps the window without waiting for a reply.
        gpuClose window.Client
        hidePicker picker
    gpuClientAvailable window.Client

let closePicker (picker: Picker) : unit =
    hidePicker picker
    gpuClose picker.Window.Client

// ---- Wiring -----------------------------------------------------------------

let wire () =
    let struct (image, a) = wireWindow "Image editor" 20 42 true
    let struct (pdf, b) = wireWindow "PDF viewer" 524 42 true
    let struct (editor, c) = wireWindow "F# editor" 20 400 true
    // The clipboard is granted to the editor alone.
    let struct (editor, c) = gpuGrantPaste editor c
    let struct (lights, d) = wireWindow "Wasm Lights" 524 400 true
    struct ([| image; pdf; editor; lights |], [| a; b; c; d |])

// Only the boot composer touches fw_cfg. Only the viewer receives the pack.
let readPages file =
    if file >>> 16 <> int64 PdfPages.size then failwith "PDF boot document size"
    fwcfgSel (int (file &&& 65535L))
    PdfPages.pages (fun length -> Array.init length (fun _ -> byte (fwcfgByte ())))

let launch port index pages environment =
    // The editor may stage a second document and a save beside the open one.
    let heap = if index = 2 then 16777216L<bytes> else 8388608L<bytes>
    let id =
        spawnWithEndpointWiring "native-app" 0 (heapSize heap) 131072L<bytes>
            (fun owner ->
                let moved = gpuBindPort port owner
                if not (gpuPortAvailable moved) then None
                else
                    match environment with
                    | None -> Some (moved, index, pages, None)
                    | Some env ->
                        match CapRpc.bindRoot env owner with
                        | Some bound -> Some (moved, index, pages, Some bound)
                        | None -> None) run
    if int64 id = 0L then
        gpuClosePort port
        Option.iter (fun env -> CapRpc.release env |> ignore) environment
        putS "[APPS] FAIL wiring\n"
    id

let start (clients: GpuPort[]) (pages: PdfPages.Page[]) (environments: CapRpc.Worker[]) =
    if environments.Length <> 0 && environments.Length <> clients.Length then failwith "app environments"
    for i = 0 to clients.Length - 1 do
        let env = if environments.Length = 0 then None else Some (CapRpc.remote environments.[i])
        launch clients.[i] i (if i = 1 then pages else [||]) env |> ignore
