module NativeWindowHost

module Wire = WindowWire
module RenderStream = Rbt.Renderer.RenderStream

// Only the adapter can see the actor instance, directed window lane, grant
// handles and optional blend provider. Commands never contain host addresses.
let private call instance word =
    match rtActorCall instance word with
    | Some response -> response
    | None -> Wire.fault

let private validRect width height word =
    let w = Wire.width word
    let h = Wire.height word
    w > 0 && h > 0 && Presentation.damageFits width height (Wire.x word) (Wire.y word) w h

// Draw one textGlyph command from the host's own atlas. The clip has already
// been checked against the surface, so no plotted pixel can leave it.
let private textGlyph (fb: KPtr) stride clip color fontRead fontLength word =
    let scalar = int word &&& 0xffffff
    if not (Wire.validScalar scalar) then false
    else
        let plot x y coverage =
            if coverage > 0 then
                let offset = (y * stride + x * 4) * 1<bytes>
                let rgb =
                    if coverage = 255 then color
                    else UiTextBlend.blend color (kRd32 fb offset) coverage
                kWr32 fb offset rgb
        let left = Wire.x clip
        let top = Wire.y clip
        UiTextRaster.draw fontRead fontLength scalar (Wire.first word) (Wire.second word)
            left top (left + Wire.width clip) (top + Wire.height clip) plot
        true

/// Words in one batch of paintText: a page after its 8-byte header.
let textBatch = 511

/// Finish a tightly packed frame with text that its producer has no glyphs for.
/// `fetch start` has the untrusted producer write its commands from index start on
/// at page +8 and returns their number, 0 at the end. Only opaque brushes, clips
/// and text glyphs are accepted, at most Wire.maxCommands in all. The producer
/// learns nothing of the atlas. False if any command was invalid.
let paintText (fb: KPtr) width height (page: KPtr) (fetch: int -> int64) : bool =
    let struct (fontRead, fontLength) = UiTextAsset.reader ()
    let stride = width * 4
    let mutable clip = Wire.rect Wire.clipTag 0 0 width height
    let mutable color = 0
    let mutable total = 0
    let mutable ok = true
    let mutable more = true
    while ok && more do
        let count = fetch total
        if count = 0L then more <- false
        elif count < 0L || count > int64 textBatch || count > int64 (Wire.maxCommands - total) then ok <- false
        else
            let mutable i = 0
            while ok && i < int count do
                let word = kRd64 page ((8 + i * 8) * 1<bytes>)
                let kind = Wire.tag word
                if kind = Wire.brushTag && uint32 (word >>> 24) = 0u then color <- int word &&& 0xffffff
                elif kind = Wire.clipTag && validRect width height word then clip <- word
                elif kind = Wire.textGlyphTag then ok <- textGlyph fb stride clip color fontRead fontLength word
                else ok <- false
                i <- i + 1
            total <- total + int count
    ok

let private paint instance renderer buffer width height first =
    let fb = bufAddrPtr buffer
    let stride = width * 4
    if kIsNull fb || bufRefs buffer <> 1 || not (Presentation.fits (bufLen buffer) stride width height) then
        struct (Wire.fault, false)
    else
        let mutable ok = true
        let mutable clip = Wire.rect Wire.clipTag 0 0 width height
        let mutable color = 0
        let struct (fontRead, fontLength) = UiTextAsset.reader ()
        let mutable loaded = false
        let mutable submitted = false
        let mutable remaining = Wire.maxCommands
        let mutable word = first
        while ok && not submitted do
            let kind = Wire.tag word
            if word = Wire.submit then submitted <- true
            elif remaining = 0 then ok <- false
            elif kind = Wire.brushTag then
                let foreground = uint32 (word >>> 24)
                color <- int word &&& 0xffffff
                if foreground <> 0u then
                    match renderer with
                    | None -> color <- int (Rbt.Renderer.PixelRaster.blend foreground (uint32 color))
                    | Some image ->
                        match boxCall image ((int64 foreground <<< 32) ||| int64 color) with
                        | Some result -> color <- int result; loaded <- true
                        | None -> ok <- false
            elif kind = Wire.fillTag && validRect width height word then
                let x = Wire.x word
                let y = Wire.y word
                let w = Wire.width word
                for row = y to y + Wire.height word - 1 do
                    gpuFillSpanK (kAdd fb ((row * stride + x * 4) * 1<bytes>)) w color
            elif kind = Wire.clipTag && validRect width height word then clip <- word
            elif kind = Wire.textGlyphTag then ok <- textGlyph fb stride clip color fontRead fontLength word
            elif kind = Wire.glyphTag then
                let x = Wire.first word
                let y = Wire.second word
                let glyph = (int word &&& 127) * fontH
                let right = min (x + fontW) (Wire.x clip + Wire.width clip)
                let bottom = min (y + fontH) (Wire.y clip + Wire.height clip)
                for row = max y (Wire.y clip) to bottom - 1 do
                    let bits = fontGlyphs.[glyph + row - y]
                    for col = max x (Wire.x clip) to right - 1 do
                        if bits &&& (0x80 >>> (col - x)) <> 0 then
                            kWr32 fb ((row * stride + col * 4) * 1<bytes>) color
            else ok <- false
            remaining <- remaining - 1
            if ok && not submitted then word <- call instance Wire.next
        struct ((if ok then Wire.submit else Wire.fault), loaded)

/// Paint an input method actor's candidate panel into a private buffer.
let paintPanel actor buffer width height =
    let struct (result, _) = paint actor None buffer width height (call actor Wire.next)
    result = Wire.submit

// The actor cannot choose a GPU context, a target window or an upload
// handle. Submit only a complete, bounded batch against its own render lane.
let private accelerate instance client sid serial gpu width height header =
    let n = Wire.gpuCount header
    if n < 1 || n > 4 || header <> Wire.gpuFrame (int header &&& 0xffffff) n then false
    else
        let mutable ok = true
        let commands = Array.init n (fun _ ->
            let a = call instance Wire.next
            let b = call instance Wire.next
            let x, y, u, v = Wire.x a, Wire.y a, Wire.width a, Wire.height a
            let color = int b &&& 0xffffff
            if Wire.tag b <> 24 then ok <- false
            if Wire.tag a = 23 then
                RenderStream.Triangle(x, y, u, v, Wire.first b, Wire.second b, color)
            else
                if Wire.tag a <> 22 || u <= x || v <= y then ok <- false
                RenderStream.FillRect(x, y, u, v, color))
        if not ok || call instance Wire.next <> Wire.submit then false
        else
            let encode frame = RenderStream.encode frame width height (int header) commands
            match NativeRender.draw gpu width height encode with
            | None -> false
            | Some image ->
                let sent = NativeRender.present client sid serial image
                NativeRender.release image
                sent

let private serve instance client sid initialSerial initialStates initialWidth initialHeight renderer first second gpu machines probe trace =
    let send = call instance
    let input = NativeInput.create send trace
    let mutable serial = -1
    let mutable width = 0
    let mutable height = 0
    // The machines UI handles raw keys itself, so it gets no text grant.
    let mutable status =
        match machines with
        | Some _ -> send (Wire.bind false)
        | None -> send (Wire.bindText (Option.isSome gpu))
    // The input session stays in this adapter; the actor never sees a word of it.
    let binding = InputSession.create ()
    let adopt () =
        let struct (source, lease) = InputSession.current binding
        status <- NativeInput.source input source lease status
    // Exchange queued requests and replies between the actor and its scoped
    // machine client. This may turn an idle actor into a dirty or stopped one.
    let pump () =
        match machines with
        | Some transport when status = Wire.idle || status = Wire.redraw ->
            status <- MachineTransport.pump transport send status
        | _ -> ()
    let mutable accelerated = false
    let mutable front = second
    let mutable spare = first
    let mutable submitted = -1
    let mutable stale = -1
    let mutable ready = false
    let mutable loaded = false
    let release buf = if buf <> 0 && buf <> first && buf <> second then bufRelease buf
    let configure next states w h =
        if next > serial then
            if w <= 0 || w > Wire.maxExtent || h <= 0 || h > Wire.maxExtent || send (Wire.configure next) <> Wire.idle then
                status <- Wire.fault
            else
                serial <- next
                width <- w
                height <- h
                status <- send (Wire.geometry w h states)
    let receive n m =
        let p = msgPayloadK m
        if n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
            let q = kStruct<CompEvConfigure> p
            if q.Sid = sid then configure q.Serial q.States q.W q.H
        elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
            let q = kStruct<CompEvKey> p
            if q.Sid = sid then
                status <- NativeInput.key input q.Code q.Value q.Mods
                if probe && q.Code = 30 && q.Value = 1 && status <> Wire.fault then putS "[NEST] key delivered\n"
        elif n = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
            let q = kStruct<CompEvPointer> p
            if q.Sid = sid then status <- send (Wire.pointer (q.X >>> 8) (q.Y >>> 8) q.Buttons)
        elif n = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1 then
            let q = kStruct<CompEvButton> p
            if q.Sid = sid then
                if q.Value = 1 then status <- NativeInput.cancel input
                if status = Wire.idle || status = Wire.redraw then status <- send (Wire.button q.Code q.Value)
        elif n = COMP_EV_AXIS_SIZE && compMsgOk p COMP_EV_AXIS_HDR = 1 then
            let q = kStruct<CompEvAxis> p
            if q.Sid = sid then status <- send (Wire.axis q.Wheel q.HWheel)
        elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
            let q = kStruct<CompEvFocus> p
            if q.Sid = sid then
                // A session precedes its focus-in; without one, no old source remains.
                if q.In = 1 then adopt () else InputSession.clear binding
                status <- NativeInput.focus input (q.In = 1)
        elif n = COMP_EV_FRAME_DONE_SIZE && compMsgOk p COMP_EV_FRAME_DONE_HDR = 1 then
            let q = kStruct<CompEvFrameDone> p
            if q.Sid = sid then status <- send (Wire.presented q.Serial)
        elif n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then
            if (kStruct<CompEvClose> p).Sid = sid then
                NativeInput.revoke input
                status <- send Wire.close
        elif InputSession.accept binding p n sid then adopt ()
    if status = Wire.idle then
        configure initialSerial initialStates initialWidth initialHeight
        if initialStates &&& COMP_ST_FOCUSED <> 0 && (status = Wire.idle || status = Wire.redraw) then
            status <- NativeInput.focus input true
    pump ()
    status <- NativeInput.refresh input width height status
    let events = gpuFrameEvents client
    while status = Wire.idle || status = Wire.redraw do
        if status = Wire.redraw && serial <> stale then
            let damage = send Wire.beginFrame
            if damage = Wire.stop then status <- Wire.stop
            elif Wire.tag damage <> Wire.damageTag || not (validRect width height damage) || gpuFramePending client then
                status <- Wire.fault
            else
                let head = send Wire.next
                accelerated <- Wire.tag head = 21
                let sent =
                    if accelerated then
                        match gpu with
                        | None -> false
                        | Some context -> accelerate instance client sid serial context width height head
                    else
                        let bytes = width * height * 4
                        if spare <> 0 && bufLen spare <> bytes then
                            release spare
                            spare <- 0
                        if spare = 0 then spare <- bufAllocTry bytes
                        if spare = 0 then false
                        else
                            let struct (result, usedRenderer) = paint instance renderer spare width height head
                            loaded <- usedRenderer
                            result = Wire.submit && gpuQueueFrame client sid serial spare (width * 4)
                                                        (Wire.x damage) (Wire.y damage) (Wire.width damage) (Wire.height damage)
                submitted <- serial
                status <- if sent then Wire.idle else Wire.fault
        else
            let n = syncUntil events deadlineNever
            if n = GPU_FRAME_RELEASED then
                // A superseded configure releases the submission rather than
                // the front. Do not resubmit it before a newer configure.
                let accepted = gpuFrameAccepted client
                if accepted then
                    if not accelerated then
                        let old = front
                        front <- spare
                        spare <- old
                    if submitted = serial && not ready then
                        if Option.isSome machines then putS "[MACHINES] software frame presented\n"
                        elif probe then putS "[RENDER-PROBE] nested software PASS\n"
                        elif accelerated then putS "[WINDOW] GPU frame presented\n"
                        else putS "[WINDOW] software frame presented\n"
                        ready <- true
                    if loaded then putS "[RENDER-PROBE] loaded renderer tint PASS\n"
                else stale <- submitted
                status <- send (Wire.released accepted)
            else
                let m = if n > 0 then gpuClientReadEvent client n else 0
                if m <= 0 then status <- send Wire.disconnected
                else
                    receive n m
                    msgRelease m
            pump ()
        status <- NativeInput.refresh input width height status
        status <- NativeInput.syncPanel input client sid serial paintPanel status
    NativeInput.revoke input
    release front
    release spare
    if status <> Wire.stop || (probe && not ready) then putS "[WINDOW] native window FAIL\n"

let private run client sid serial states width height renderer first second gpu machines probe trace =
    match rtActorOpen (if Option.isSome machines then 15 else 3) with
    | None -> putS "[WINDOW] native window unavailable FAIL\n"
    | Some instance ->
        serve instance client sid serial states width height renderer first second gpu machines probe trace
        rtActorClose instance

let runProbe client sid serial states width height renderer first second =
    run client sid serial states width height renderer first second None None true false

// A normal launch does not inherit the probe's factory, test surface or
// renderer. The first CONFIGURE is delivered through the normal event loop.
let private openWindow port render machines width height trace =
    bufCapStrict ()
    let client = gpuOpen port
    let gpu = Option.map NativeRender.connect render
    let flags = COMP_F_OPAQUE ||| COMP_F_DECORATED ||| COMP_F_RESIZABLE
    let sid = createWindow client width height flags 0 0 false
    if sid >= 0 then
        run client sid -1 0 0 0 None 0 0 gpu machines false trace
        gpuDestroyWindow client sid |> ignore
        putS "[WINDOW] closed\n"
    else putS "[WINDOW] cannot open window FAIL\n"
    Option.iter NativeRender.close gpu
    gpuClose client

let private launch (port, render, width, height, trace) =
    openWindow port render None width height trace

/// Consumes the window port and the optional render lane.
let spawn window (render: Render.Port option) width height trace =
    let wire owner =
        let bound = gpuBindPort window owner
        let context = Option.bind (Render.move owner false) render
        if gpuPortAvailable bound && Option.isSome context = Option.isSome render then
            Some (bound, context, width, height, trace)
        else None
    let id = spawnWithEndpointWiring "native-window" 0 (heapSize 4194304L<bytes>) 131072L<bytes> wire launch
    if id = 0L<procidentity> then
        gpuClosePort window
        Option.iter Render.close render
        putS "[WINDOW] cannot launch FAIL\n"
    id

let private launchMachines (port, machines, width, height) =
    openWindow port None (Some machines) width height false
    MachineTransport.closeClient machines

/// Consumes both the window port and the client. The child gets only those
/// two, rebound to its own identity, and no render port.
let spawnMachines window (client: MachineTransport.Client) width height : ProcIdentity =
    let wire owner =
        let bound = gpuBindPort window owner
        if not (gpuPortAvailable bound) then None
        else
            let moved = MachineTransport.moveClient client owner
            if MachineTransport.clientAvailable moved then Some (bound, moved, width, height) else None
    let id =
        if not (MachineTransport.clientAvailable client) then 0L<procidentity>
        else spawnWithEndpointWiring "machines" 0 (heapSize 4194304L<bytes>) 131072L<bytes> wire launchMachines
    if id = 0L<procidentity> then
        gpuClosePort window
        MachineTransport.closeClient client
        putS "[MACHINES] cannot launch FAIL\n"
    id
