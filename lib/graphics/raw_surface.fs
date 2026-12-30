module RawSurface

// Front, in-flight, staged and (only when replacing a staged frame) paint.
// The fourth keeps the last good snapshot intact if the painter fails.
let slotCount = 4

type private RootlessSlot = {
    mutable Win32Sid: int
    mutable CompSid: int
    mutable Serial: int
    mutable Configured: bool
    mutable Presented: bool
    mutable LastCommitSeq: int
    mutable Decorated: bool
    mutable TitleHash: int
    mutable CropX: int
    mutable CropY: int
    mutable Win32X: int
    mutable Win32Y: int
    mutable CompX: int
    mutable CompY: int
    mutable Width: int
    mutable Height: int
    // Once rendered directly, GDI snapshots never replace this slot's front.
    mutable Direct: bool
    Buffers: int[]
}

// The host can distinguish chords even if the modifier was pressed before
// focus arrived. Only Scalar crosses the guest ABI; key bits 18..23 stay zero.
[<Struct>]
type RawInput = { Scalar: int; Mods: int }

// One client is owned by a single worker. Only snapshots and finished GPU
// images, never the source section or its mappings, go to the compositor.
type Client = private {
    Gpu: GpuClient
    // This lane only. Inputs also has the children's lanes, and is rebuilt
    // on membership changes, so that polling never allocates an event tree.
    Events: Event
    mutable Inputs: Event
    // RenderRoot token of the records this client presents; 0 is ordinary.
    Root: int
    mutable Children: Client[]
    mutable RouteEpoch: int
    mutable FocusRoot: int
    mutable Routed: RawInput
    Resizable: bool
    // Only for a trusted input adapter, which owns it: the present input session.
    Input: InputSession.Binding option
    mutable Width: int
    mutable Height: int
    mutable Stride: int
    mutable Length: int
    mutable Sid: int
    mutable Serial: int
    mutable Configured: bool
    mutable InitialFocus: bool
    mutable CloseRequested: bool
    Buffers: int[]
    Rootless: bool
    BaseX: int
    BaseY: int
    VirtualW: int
    VirtualH: int
    Slots: RootlessSlot[]
    mutable HdrHandle: int
    HdrBuf: KPtr
    mutable FocusedSlot: int
    // Counts the times one of this lane's windows gained the focus.
    mutable FocusEpoch: int64
    // Identity under which this child captured relative motion; Sid -1 is none.
    mutable PointerSurface: int
    mutable PointerSid: int
    mutable PointerSerial: int
    mutable LastSlowInput: int64<tsc>
}

let private rootlessMagic = 0x524C4632
let private rootlessMaxSlots = Presentation.factoryCapacity
let private rootlessMaxPacked = 16
let private rootlessMaxChildren = 8
let private rootlessHdrSize = 4096
let private rootlessWinOff = 64
let private rootlessWinStride = 96
let private rootlessRenderRoot = 60
let private rootlessRolePopup = 2
let private rootlessFlagSsd = 2

// Scalar input ABI (high byte is the tag, zero is idle, -1 means lost):
// 01 key, 03 button: value in bits 16..17, evdev code in bits 0..15.
// 02 pointer: nonnegative x in bits 0..11, y in bits 12..23.
// 04 wheel: signed evdev vertical in bits 0..11, horizontal in bits 12..23.
// 05 focus: bit 0 is in/out; on out the reader releases all held input.
// 06 close: stop using this surface; reset or retire it.
// 07 resize: only for opt-in resizable clients; read the new size and
// invalidate the raster and all per-slot damage histories before painting.
// 08 input session: only for adapter clients, and without data. The session is
// in the adapter's binding, which a focus-in must also read.
let private keyTag = 0x01000000
let private pointerTag = 0x02000000
let private buttonTag = 0x03000000
let private wheelTag = 0x04000000
let private focusTag = 0x05000000
let private closeTag = 0x06000000
let resizeTag = 0x07000000
let internal sessionTag = 0x08000000

let size (s: Client) = struct (s.Width, s.Height)

let private newSlot () =
    { Win32Sid = 0; CompSid = -1; Serial = -1; Configured = false; Presented = false
      LastCommitSeq = -1; Decorated = false; TitleHash = 0; CropX = 0; CropY = 0
      Win32X = 0; Win32Y = 0; CompX = 0; CompY = 0; Width = 0; Height = 0
      Direct = false; Buffers = Array.zeroCreate slotCount }


let private releaseBuffers (buffers: int[]) =
    for i = 0 to buffers.Length - 1 do
        if buffers.[i] <> 0 then
            bufRelease buffers.[i]
            buffers.[i] <- 0

let private clearSlot (slot: RootlessSlot) =
    slot.Win32Sid <- 0
    slot.CompSid <- -1
    slot.Serial <- -1
    slot.Configured <- false
    slot.Presented <- false
    slot.LastCommitSeq <- -1
    slot.Decorated <- false
    slot.TitleHash <- 0
    slot.CropX <- 0
    slot.CropY <- 0
    slot.Win32X <- 0
    slot.Win32Y <- 0
    slot.CompX <- 0
    slot.CompY <- 0
    slot.Width <- 0
    slot.Height <- 0
    slot.Direct <- false
    releaseBuffers slot.Buffers

let private clearPointer (s: Client) =
    s.PointerSurface <- 0
    s.PointerSid <- -1
    s.PointerSerial <- -1

// Release under the captured identity, even if the slot has since changed.
let private dropPointer (s: Client) =
    let sid = s.PointerSid
    let serial = s.PointerSerial
    clearPointer s
    sid >= 0 && gpuClientAvailable s.Gpu && gpuRelativePointer s.Gpu sid serial 0 = 1

let private clearSurface (s: Client) =
    clearPointer s
    s.Sid <- -1
    s.Serial <- -1
    s.Configured <- false
    s.InitialFocus <- false
    s.CloseRequested <- false
    Option.iter InputSession.clear s.Input
    releaseBuffers s.Buffers
    for i = 0 to s.Slots.Length - 1 do
        clearSlot s.Slots.[i]
    s.FocusedSlot <- -1

let private releaseHdr (s: Client) =
    if s.HdrHandle <> 0 then
        bufRelease s.HdrHandle
        s.HdrHandle <- 0

let private closeLane (s: Client) =
    gpuClose s.Gpu
    clearSurface s
    releaseHdr s

let private disconnect (s: Client) =
    if s.Children.Length > 0 then
        // Closing each lane reaps its windows; children have no children.
        for child in s.Children do closeLane child
        s.Children <- [||]
        s.Inputs <- s.Events
        s.RouteEpoch <- s.RouteEpoch + 1
    s.FocusRoot <- 0
    closeLane s

let private destroyCompSid (s: Client) compSid =
    gpuClientAvailable s.Gpu && (compSid < 0 || gpuDestroyWindow s.Gpu compSid)

let private destroySurface (s: Client) =
    let ok = destroyCompSid s s.Sid
    // If destroy could not complete, closing the lane reaps the window and
    // any references still owned by the compositor.
    if ok then clearSurface s else disconnect s
    ok

let private destroySlot (s: Client) idx =
    let slot = s.Slots.[idx]
    let compSid = slot.CompSid
    if compSid >= 0 && compSid = s.PointerSid then dropPointer s |> ignore
    let ok = if compSid >= 0 then destroyCompSid s compSid else true
    if ok then
        clearSlot slot
        if s.FocusedSlot = idx then s.FocusedSlot <- -1
    else
        disconnect s
    ok

let private destroyAllSlots (s: Client) =
    let mutable ok = true
    let mutable i = 0
    while ok && i < s.Slots.Length do
        if s.Slots.[i].Win32Sid <> 0 || s.Slots.[i].CompSid >= 0 then
            ok <- destroySlot s i
        i <- i + 1
    ok

let private findSlotByCompSid (s: Client) compSid =
    let mutable i = 0
    while i < s.Slots.Length && not (s.Slots.[i].Win32Sid <> 0 && s.Slots.[i].CompSid = compSid) do
        i <- i + 1
    if i < s.Slots.Length then i else -1

let private findSlotByWin32Sid (s: Client) win32Sid =
    let mutable i = 0
    while i < s.Slots.Length && s.Slots.[i].Win32Sid <> win32Sid do
        i <- i + 1
    if i < s.Slots.Length then i else -1

let private allocSlot (s: Client) =
    let mutable i = 0
    while i < s.Slots.Length && s.Slots.[i].Win32Sid <> 0 do
        i <- i + 1
    if i < s.Slots.Length then i else -1

let private titleHashOf (hdr: KPtr) titleOff =
    let mutable h = 0x811C9DC5
    let mutable len = 0
    let mutable stop = false
    while not stop && len < 31 do
        let b = int (kRd8 hdr ((titleOff + len) * 1<bytes>)) &&& 0xff
        if b = 0 then stop <- true
        else
            h <- (h ^^^ b) * 0x01000193
            len <- len + 1
    if len = 0 then 0 else (h ||| 1)

let private setSlotTitle (s: Client) compSid (hdr: KPtr) titleOff =
    let mutable len = 0
    let mutable stop = false
    while not stop && len < 31 do
        let b = int (kRd8 hdr ((titleOff + len) * 1<bytes>)) &&& 0xff
        if b = 0 then stop <- true
        else len <- len + 1
    if len > 0 then
        titleWindow s.Gpu compSid len (fun i -> kRd8 hdr ((titleOff + i) * 1<bytes>)) |> ignore

let private wheelBits (n: int64) = int (max (-2048L) (min 2047L n)) &&& 0xFFF

let private scalar word = { Scalar = word; Mods = 0 }

// The input timestamp survives both compositor hops. Rate-limit by client
// so a backed-up pointer queue cannot itself flood the kernel log.
let private noteInput (s: Client) stamp =
    let now = cycles ()
    let rate = int64 (max 1 tscPerUs)
    let ticks = int64 now - stamp
    if stamp > 0L && ticks >= 33000L * rate && int64 (now - s.LastSlowInput) >= 1000000L * rate then
        s.LastSlowInput <- now
        let stats = rtProcSchedSnapshot (selfPid ())
        putS "[GFX] slow input pid="; putd (getMyPid ())
        putS " us="; putd (int (ticks / rate))
        putS " max-ready-us="; putd (int (int64 stats.MaxReadyTicks / rate)); nl ()

// Too large an adapter window stays open, unpainted, until it is resized again.
let private paintable (s: Client) = s.Input.IsNone || s.Length * 1<bytes> <= UmSection.maxSize

let private decodeEvent (s: Client) p n =
    if n < 12 then scalar 0
    else
        let evSid = kRd32 p 8<bytes>
        if not s.Rootless then
            if evSid <> s.Sid then scalar 0
            elif n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
                let q = kStruct<CompEvConfigure> p
                let same = q.W = s.Width && q.H = s.Height
                if q.Serial < 0 || q.Serial < s.Serial then scalar 0
                // The same serial must not change the size.
                elif s.Resizable && s.Input.IsSome && q.Serial = s.Serial then scalar 0
                elif s.Resizable && (q.W <= 0 || q.W > 4096 || q.H <= 0 || q.H > 4096) then scalar -1
                else
                    // A new serial drops any frame in flight, even at the same size.
                    let renewed = s.Input.IsSome && s.Serial >= 0 && q.Serial > s.Serial
                    if s.Serial < 0 then s.InitialFocus <- (q.States &&& COMP_ST_FOCUSED) <> 0
                    s.Serial <- q.Serial
                    if not s.Resizable then
                        s.Configured <- same
                        scalar 0
                    elif same then
                        s.Configured <- paintable s
                        scalar (if renewed then resizeTag else 0)
                    else
                        // In-flight frames keep their own references. New slots
                        // must be sized for this serial, not the former stride.
                        releaseBuffers s.Buffers
                        s.Width <- q.W
                        s.Height <- q.H
                        s.Stride <- q.W * 4
                        s.Length <- s.Stride * q.H
                        s.Configured <- paintable s
                        scalar resizeTag
            elif n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then scalar closeTag
            elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
                let q = kStruct<CompEvFocus> p
                if q.In = 0 then Option.iter InputSession.clear s.Input
                if q.In = 0 || q.In = 1 then scalar (focusTag ||| q.In) else scalar 0
            elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
                let q = kStruct<CompEvKey> p
                if q.Code <= 0 || q.Code > 0xFFFF || q.Value < 0 || q.Value > 2 then scalar 0
                else { Scalar = keyTag ||| (q.Value <<< 16) ||| q.Code; Mods = q.Mods }
            elif n = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
                let q = kStruct<CompEvPointer> p
                noteInput s q.Tsc
                let x = max 0 (min (s.Width - 1) (q.X >>> 8))
                let y = max 0 (min (s.Height - 1) (q.Y >>> 8))
                scalar (pointerTag ||| (y <<< 12) ||| x)
            elif n = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1 then
                let q = kStruct<CompEvButton> p
                noteInput s q.Tsc
                if q.Code < 0x110 || q.Code > 0x114 || (q.Value <> 0 && q.Value <> 1) then scalar 0
                else scalar (buttonTag ||| (q.Value <<< 16) ||| q.Code)
            elif n = COMP_EV_AXIS_SIZE && compMsgOk p COMP_EV_AXIS_HDR = 1 then
                let q = kStruct<CompEvAxis> p
                scalar (wheelTag ||| (wheelBits (int64 q.HWheel) <<< 12) ||| wheelBits (-(int64 q.Wheel)))
            else
                match s.Input with
                | Some input when InputSession.accept input p n s.Sid -> scalar sessionTag
                | _ -> scalar 0
        else
            let idx = findSlotByCompSid s evSid
            if idx < 0 then scalar 0
            else
                let slot = s.Slots.[idx]
                if n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
                    let q = kStruct<CompEvConfigure> p
                    if q.Serial >= 0 && q.Serial >= slot.Serial then
                        if slot.Serial < 0 && (q.States &&& COMP_ST_FOCUSED) <> 0 then
                            s.InitialFocus <- true
                            s.FocusedSlot <- idx
                            s.FocusEpoch <- s.FocusEpoch + 1L
                        slot.Serial <- q.Serial
                        slot.Configured <- q.W = slot.Width && q.H = slot.Height
                    scalar 0
                elif n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then scalar closeTag
                elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
                    let q = kStruct<CompEvFocus> p
                    if q.In = 1 then
                        s.FocusedSlot <- idx
                        s.FocusEpoch <- s.FocusEpoch + 1L
                        scalar (focusTag ||| 1)
                    elif q.In = 0 then
                        if idx = s.FocusedSlot then
                            s.FocusedSlot <- -1
                            scalar (focusTag ||| 0)
                        else scalar 0
                    else scalar 0
                elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
                    let q = kStruct<CompEvKey> p
                    if q.Code <= 0 || q.Code > 0xFFFF || q.Value < 0 || q.Value > 2 then scalar 0
                    else { Scalar = keyTag ||| (q.Value <<< 16) ||| q.Code; Mods = q.Mods }
                elif n = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
                    let q = kStruct<CompEvPointer> p
                    noteInput s q.Tsc
                    let lx = q.X >>> 8
                    let ly = q.Y >>> 8
                    let vx = max 0 (min (s.VirtualW - 1) (slot.Win32X + slot.CropX + lx))
                    let vy = max 0 (min (s.VirtualH - 1) (slot.Win32Y + slot.CropY + ly))
                    scalar (pointerTag ||| (vy <<< 12) ||| vx)
                elif n = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1 then
                    let q = kStruct<CompEvButton> p
                    noteInput s q.Tsc
                    if q.Code < 0x110 || q.Code > 0x114 || (q.Value <> 0 && q.Value <> 1) then scalar 0
                    else scalar (buttonTag ||| (q.Value <<< 16) ||| q.Code)
                elif n = COMP_EV_AXIS_SIZE && compMsgOk p COMP_EV_AXIS_HDR = 1 then
                    let q = kStruct<CompEvAxis> p
                    scalar (wheelTag ||| (wheelBits (int64 q.HWheel) <<< 12) ||| wheelBits (-(int64 q.Wheel)))
                else scalar 0

// Invalid record framing has no recoverable boundary. Likewise, if the
// pool could not materialize a record, losing a key-up is not safe to hide.
let private consumeEvent (s: Client) n =
    if n = GPU_FRAME_RELEASED then scalar 0
    elif n < 4 || n > 64 || (n &&& 3) <> 0 then
        disconnect s
        scalar -1
    else
        let m = gpuClientReadEvent s.Gpu n
        if m <= 0 then
            disconnect s
            scalar -1
        else
            let result = decodeEvent s (msgPayloadK m) n
            msgRelease m
            result

// Out of band, like GPU_FRAME_RELEASED: a child's decoded input is in Routed.
let private childInput = -5

// Lanes are not mutually ordered: a focus-out from the old owner can follow
// the focus-in of the new one. Only the current owner may drop the focus.
let private trackFocus (s: Client) root (input: RawInput) =
    if input.Scalar = (focusTag ||| 1) then
        s.FocusRoot <- root
        input
    elif input.Scalar = focusTag && s.FocusRoot <> root then scalar 0
    else input

let private findChild (s: Client) root =
    let mutable i = 0
    while i < s.Children.Length && s.Children.[i].Root <> root do
        i <- i + 1
    if i < s.Children.Length then i else -1

let rec private setRoutes (s: Client) (children: Client[]) =
    let mutable inputs = s.Events
    for child in children do
        inputs <- Choose (inputs, Wrap (child.Events, fun n ->
            s.Routed <- routeInput s child n
            childInput))
    s.Children <- children
    s.Inputs <- inputs
    s.RouteEpoch <- s.RouteEpoch + 1
    if findChild s s.FocusRoot < 0 then s.FocusRoot <- 0

// A closed lane is always ready, so a lost child must leave the event tree.
and private reapRoutes (s: Client) =
    let mutable live : Client[] = [||]
    for child in s.Children do
        if gpuClientAvailable child.Gpu then live <- Array.append live [| child |]
        else closeLane child
    if live.Length <> s.Children.Length then setRoutes s live

// Losing one render client does not lose the desktop. If it had the focus,
// report focus-out so that the reader releases any held input.
and private routeInput (s: Client) (child: Client) n : RawInput =
    let input = consumeEvent child n
    if input.Scalar = -1 then
        let focused = s.FocusRoot = child.Root
        reapRoutes s
        scalar (if focused then focusTag else 0)
    else trackFocus s child.Root input

let private consumeInput (s: Client) n =
    if n = childInput then s.Routed else trackFocus s 0 (consumeEvent s n)

// A prefetched CLOSE may still be behind key events in a pager queue.
// Don't reject a final present before the guest has seen the close.
let private readInput (s: Client) n =
    let input = consumeInput s n
    if input.Scalar = closeTag then s.CloseRequested <- true
    input

let private awaitConfigure (s: Client) =
    let deadline = deadlineInMs 5000L<ms>
    let mutable count = 0
    let mutable waiting = true
    // Old-generation records can still be in the event ring after reset.
    while waiting && s.Serial < 0 && count < 128 && not (deadlinePassed deadline) do
        let n = syncUntil s.Events deadline
        if n = NOT_READY then waiting <- false
        else waiting <- (readInput s n).Scalar >= 0 && not s.CloseRequested
        count <- count + 1
    // CONFIGURE carries the starting focus state. The new reader owns no
    // input state before that message; subsequent events are read by poll.
    (s.Configured || (s.Resizable && s.Serial >= 0)) && not s.CloseRequested

let private awaitSlotConfigure (s: Client) idx =
    let slot = s.Slots.[idx]
    let deadline = deadlineInMs 5000L<ms>
    let mutable count = 0
    let mutable waiting = true
    while waiting && slot.Serial < 0 && count < 128 && not (deadlinePassed deadline) do
        let n = syncUntil s.Events deadline
        if n = NOT_READY then waiting <- false
        else waiting <- (readInput s n).Scalar >= 0 && not s.CloseRequested
        count <- count + 1
    slot.Configured && not s.CloseRequested

let private createSurfaceAt (s: Client) (x: int) (y: int) (pad: int) =
    let flags = COMP_F_OPAQUE ||| COMP_F_DECORATED ||| (if s.Resizable then COMP_F_RESIZABLE else 0)
    s.Sid <- createWindow s.Gpu s.Width s.Height flags x y (pad = -1)
    if s.Sid < 0 then false
    elif awaitConfigure s then true
    else
        destroySurface s |> ignore
        false

let private createSurface (s: Client) =
    createSurfaceAt s 96 96 0

// Takes ownership of the worker's bound, event-capable GPU port, including
// on failure. Fixed clients keep their original backing size on resize.
let private openWindow (port: GpuPort) x y pad resizable (input: InputSession.Binding option) (width: int) (height: int) : Client option =
    if width <= 0 || width > 4096 || height <= 0 || height > 4096 ||
       width * height * 4<bytes> > UmSection.maxSize then
        gpuClosePort port
        None
    else
        bufCapStrict ()
        let gpu = gpuOpen port
        if not (gpuClientAvailable gpu) then None
        else
            let events = gpuFrameEvents gpu
            let s =
                { Gpu = gpu; Events = events; Inputs = events; Root = 0; Children = [||]
                  RouteEpoch = 0; FocusRoot = 0; Routed = scalar 0; Width = width; Height = height
                  Stride = width * 4; Length = width * height * 4; Sid = -1; Serial = -1
                  Configured = false; InitialFocus = false; CloseRequested = false
                  Buffers = Array.zeroCreate slotCount
                  Resizable = resizable; Input = input
                  Rootless = false; BaseX = 0; BaseY = 0; VirtualW = width; VirtualH = height
                  Slots = [||]; HdrHandle = 0; HdrBuf = kptrNull; FocusedSlot = -1; FocusEpoch = 0L
                  PointerSurface = 0; PointerSid = -1; PointerSerial = -1; LastSlowInput = 0L<tsc> }
            if createSurfaceAt s x y pad then Some s
            else
                disconnect s
                None

let openClientAt (port: GpuPort) (x: int) (y: int) (width: int) (height: int) : Client option =
    openWindow port x y -1 false None width height

let openClient (port: GpuPort) (width: int) (height: int) : Client option =
    openWindow port 96 96 0 false None width height

let openResizableClient (port: GpuPort) (width: int) (height: int) : Client option =
    openWindow port 96 96 0 true None width height

/// For a trusted host that runs the input method itself. It keeps `input` private from
/// its app; this client updates it. No session arrives unless the composer granted the
/// port candidates. A resizable client's first size may already differ from the one
/// asked for, and resizeTag also reports a new configure of the same size, which needs
/// a new frame.
let internal openAdapterClient (port: GpuPort) (input: InputSession.Binding) (resizable: bool)
                               (width: int) (height: int) : Client option =
    openWindow port 96 96 0 resizable (Some input) width height

/// Settle finished frames, then call `action` with this client's lane, window and
/// configure serial. False without calling it once the window is closing or lost.
/// A frame may still be outstanding: its release wakes pollUntil with an idle scalar.
let internal withLane (s: Client) (action: GpuClient -> int -> int -> unit) : bool =
    if s.Rootless || s.Sid < 0 || s.CloseRequested || not (gpuServiceFrames s.Gpu) then false
    else
        action s.Gpu s.Sid s.Serial
        true

let setTitle (s: Client) (title: string) : bool =
    if s.Sid < 0 || not (gpuClientAvailable s.Gpu) then false
    else
        let len = max 0 (min 40 (int (strByteLen title)))
        if len = 0 then false
        else
            titleWindow s.Gpu s.Sid len (strByteAt title)

// Children present from their parent's copy of the frame header.
let private openRootless (port: GpuPort) root (baseX: int) (baseY: int) (virtualW: int) (virtualH: int) : Client option =
    if virtualW <= 0 || virtualW > 4096 || virtualH <= 0 || virtualH > 4096 then
        gpuClosePort port
        None
    else
        bufCapStrict ()
        let gpu = gpuOpen port
        if not (gpuClientAvailable gpu) then None
        else
            let hdr = if root = 0 then bufAllocTry rootlessHdrSize else 0
            if root = 0 && hdr = 0 then
                gpuClose gpu
                None
            else
                let slots = Array.init rootlessMaxSlots (fun _ -> newSlot ())
                let events = gpuFrameEvents gpu
                let s =
                    { Gpu = gpu; Events = events; Inputs = events; Root = root; Children = [||]
                      RouteEpoch = 0; FocusRoot = 0; Routed = scalar 0; Width = virtualW; Height = virtualH
                      Stride = virtualW * 4; Length = virtualW * virtualH * 4; Sid = -1; Serial = -1
                      Configured = true; InitialFocus = false; CloseRequested = false
                      Buffers = [||]
                      Resizable = false; Input = None
                      Rootless = true; BaseX = baseX; BaseY = baseY; VirtualW = virtualW; VirtualH = virtualH
                      Slots = slots; HdrHandle = hdr
                      HdrBuf = (if hdr = 0 then kptrNull else bufAtPtr hdr 0 rootlessHdrSize)
                      FocusedSlot = -1; FocusEpoch = 0L; PointerSurface = 0; PointerSid = -1; PointerSerial = -1
                      LastSlowInput = 0L<tsc> }
                Some s

let openRootlessClient (port: GpuPort) (baseX: int) (baseY: int) (virtualW: int) (virtualH: int) : Client option =
    openRootless port 0 baseX baseY virtualW virtualH

// Consumes the port, also on failure. Records with this RenderRoot are only
// ever presented by the child. Event trees from inputEvent must be rebuilt.
let attachChild (parent: Client) (root: int) (port: GpuPort) : bool =
    reapRoutes parent
    if not parent.Rootless || parent.Root <> 0 || root <= 0 || parent.CloseRequested ||
       not (gpuClientAvailable parent.Gpu) || not (gpuPortAvailable port) ||
       parent.Children.Length >= rootlessMaxChildren || findChild parent root >= 0 then
        gpuClosePort port
        false
    else
        match openRootless port root parent.BaseX parent.BaseY parent.VirtualW parent.VirtualH with
        | None -> false
        | Some child ->
            setRoutes parent (Array.append parent.Children [| child |])
            true

let detachChild (parent: Client) (root: int) : unit =
    let i = findChild parent root
    if i >= 0 then
        let child = parent.Children.[i]
        destroyAllSlots child |> ignore
        closeLane child
        reapRoutes parent

let private detachChildren (s: Client) =
    while s.Children.Length > 0 do
        detachChild s s.Children.[0].Root

// Changes on attach, detach and loss of a child: rebuild inputEvent trees.
let internal routeEpoch (s: Client) = s.RouteEpoch

let private backBuffer (s: Client) (buffers: int[]) length =
    if not (gpuServiceFrames s.Gpu) then -1
    else
        let mutable i = 0
        while i < buffers.Length && buffers.[i] <> 0 && bufRefs buffers.[i] <> 1 do
            i <- i + 1
        if i = buffers.Length then -1
        else
            if buffers.[i] = 0 then buffers.[i] <- bufAllocTry length
            if buffers.[i] = 0 then -1 else i

let private snapshotOffset section baseOff handle length =
    let mutable offset = 0
    let mutable ok = true
    while ok && offset < length do
        let count = min (length - offset) (bufSpan handle offset)
        ok <- count > 0 &&
              UmSection.copyOut section ((baseOff + offset) * 1<bytes>) (bufAtPtr handle offset count) (count * 1<bytes>)
        offset <- offset + count
    ok

let private snapshot section handle length =
    snapshotOffset section 0 handle length

// Slots remain stable until reset. Retain drawing state per slot, never a
// handle or pointer. Damage is relative to the last accepted frame, not the
// older backing slot. Success means submitted or staged, not yet displayed.
let presentDamageWith (s: Client) (struct (x, y, w, h)) paint =
    if not s.Configured || s.CloseRequested then false
    else
        let i = backBuffer s s.Buffers s.Length
        if i < 0 then false
        else
            let handle = s.Buffers.[i]
            paint i handle s.Length &&
            gpuQueueFrame s.Gpu s.Sid s.Serial handle s.Stride x y w h

let presentWith (s: Client) paint =
    presentDamageWith s (struct (0, 0, 0, 0)) (fun _ -> paint)

// Borrows a finished GPU image of exactly the window's size, without a copy. The
// caller may release it on return. True means that the compositor accepted this
// very frame; a superseded one is false.
let internal presentImage (s: Client) (image: int) : bool =
    not s.Rootless && s.Configured && not s.CloseRequested && s.Sid >= 0 && s.Serial >= 0 &&
    gpuClientAvailable s.Gpu && vgpuImageFits image s.Width s.Height &&
    gpuPresentFrame s.Gpu s.Sid s.Serial image s.Stride true = 1

let copyPixelRange handle (pixels: uint32[]) first count =
    let mutable ok = first >= 0 && count >= 0 && first <= min pixels.Length 0x1fffffff - count
    let mutable i = first
    while ok && i < first + count do
        let offset = i * 4
        let n = min (first + count - i) (bufSpan handle offset / 4)
        let dst = if n > 0 then bufAtPtr handle offset (n * 4) else kptrNull
        ok <- not (kIsNull dst)
        if ok then
            kCopyPixels dst pixels i n
            i <- i + n
    ok

let copyPixels handle pixels count = copyPixelRange handle pixels 0 count

let presentBgra32 (s: Client) (pixels: byte[]) (w: int) (h: int) : bool =
    if w < 1 || h < 1 || w > pixels.Length / 4 / h then false
    else
        presentWith s (fun handle length ->
            if w = s.Width && h = s.Height && length >= w * h * 4 then
                let mutable offset = 0
                let mutable ok = true
                while ok && offset < length do
                    let count = min (length - offset) (bufSpan handle offset)
                    if count <= 0 then ok <- false
                    else
                        let dst = bufAtPtr handle offset count
                        ok <- not (kIsNull dst)
                        if ok then kCopyArrayBytes dst pixels offset count
                        offset <- offset + count
                ok
            else
                let dstW = s.Width
                let dstH = s.Height
                let dstStride = s.Stride
                let ox = (dstW - w) / 2
                let oy = (dstH - h) / 2
                let mutable y = 0
                while y < dstH do
                    let sy = y - oy
                    let rowOff = y * dstStride
                    let mutable x = 0
                    while x < dstW do
                        let sx = x - ox
                        let c =
                            if sx >= 0 && sx < w && sy >= 0 && sy < h then
                                let p = (sy * w + sx) * 4
                                int pixels.[p]
                                ||| (int pixels.[p + 1] <<< 8)
                                ||| (int pixels.[p + 2] <<< 16)
                                ||| (int pixels.[p + 3] <<< 24)
                            else 0xFF11151D
                        let off = rowOff + x * 4
                        let ptr = bufAtPtr handle off 4
                        kWr32 ptr 0<bytes> c
                        x <- x + 1
                    y <- y + 1
                true)

let private moveSlot (s: Client) (slot: RootlessSlot) dx dy =
    let ok = moveWindow s.Gpu slot.CompSid dx dy
    if ok then
        slot.CompX <- dx
        slot.CompY <- dy
    ok

let private createSlot (s: Client) idx win32Sid role flags ownerCompSid wx wy dx dy w h cropX cropY win32X win32Y =
    let isSsd = (flags &&& rootlessFlagSsd) <> 0
    let isPopup = role = rootlessRolePopup
    let style = COMP_F_OPAQUE ||| (if isSsd then COMP_F_DECORATED else 0)
    let factory = windowFactory s.Gpu
    let compSid =
        if isPopup && ownerCompSid >= 0 then factory.Popup(ownerCompSid, w, h, style, wx, wy)
        else factory.Create(w, h, (if isPopup then style ||| COMP_F_NO_FOCUS else style), dx, dy)
    if compSid < 0 then false
    else
        let slot = s.Slots.[idx]
        slot.Win32Sid <- win32Sid
        slot.CompSid <- compSid
        slot.Serial <- -1
        slot.Configured <- false
        slot.Presented <- false
        slot.LastCommitSeq <- -1
        slot.Decorated <- isSsd
        slot.TitleHash <- 0
        slot.CropX <- cropX
        slot.CropY <- cropY
        slot.Win32X <- win32X
        slot.Win32Y <- win32Y
        slot.CompX <- dx
        slot.CompY <- dy
        slot.Width <- w
        slot.Height <- h
        slot.Direct <- false
        if awaitSlotConfigure s idx then true
        else
            destroySlot s idx |> ignore
            false

let private ownsRecord (s: Client) (hdr: KPtr) off =
    kRd32 hdr ((off + rootlessRenderRoot) * 1<bytes>) = s.Root

// Remove any native compositor window whose Win32 HWND vanished, hid or now
// belongs to another client.
let private retireSlots (s: Client) (hdr: KPtr) count =
    let mutable ok = true
    let mutable si = 0
    while ok && si < s.Slots.Length do
        let wsid = s.Slots.[si].Win32Sid
        if wsid <> 0 then
            let mutable alive = false
            let mutable ei = 0
            while not alive && ei < count do
                let off = rootlessWinOff + ei * rootlessWinStride
                alive <- kRd32 hdr (off * 1<bytes>) = wsid && ownsRecord s hdr off
                ei <- ei + 1
            if not alive then
                ok <- destroySlot s si
        si <- si + 1
    ok

// Create, title, move/resize, and present each visible Win32 surface owned
// by this client from its committed buffer.
let private presentSlots (s: Client) (section: UmSection.Section) (hdr: KPtr) count =
    let mutable ok = not s.CloseRequested && gpuClientAvailable s.Gpu
    let mutable ei = 0
    while ok && ei < count do
        let off = rootlessWinOff + ei * rootlessWinStride
        let win32Sid = kRd32 hdr (off * 1<bytes>)
        let ownerWin32Sid = kRd32 hdr ((off + 4) * 1<bytes>)
        let role = kRd32 hdr ((off + 8) * 1<bytes>)
        let wx = kRd32 hdr ((off + 16) * 1<bytes>)
        let wy = kRd32 hdr ((off + 20) * 1<bytes>)
        let w = kRd32 hdr ((off + 24) * 1<bytes>)
        let h = kRd32 hdr ((off + 28) * 1<bytes>)
        let pixOff = kRd32 hdr ((off + 32) * 1<bytes>)
        let flags = kRd32 hdr ((off + 36) * 1<bytes>)
        let commitSeq = kRd32 hdr ((off + 40) * 1<bytes>)
        let cropX = kRd32 hdr ((off + 44) * 1<bytes>)
        let cropY = kRd32 hdr ((off + 48) * 1<bytes>)
        let win32X = kRd32 hdr ((off + 52) * 1<bytes>)
        let win32Y = kRd32 hdr ((off + 56) * 1<bytes>)
        let titleOff = off + 64
        let isSsd = (flags &&& rootlessFlagSsd) <> 0
        let isPopup = (role = rootlessRolePopup)
        let ownerIdx = if ownerWin32Sid <> 0 then findSlotByWin32Sid s ownerWin32Sid else -1
        let ownerCompSid = if ownerIdx >= 0 then s.Slots.[ownerIdx].CompSid else -1
        // An owner on another client has no surface ID here. Its popup opens
        // unowned, so replace the owner-relative position by the absolute one.
        let detached = isPopup && ownerWin32Sid <> 0 && ownerCompSid < 0
        let dx = max 0 (s.BaseX + (if detached then win32X + cropX else wx))
        let dy = max 0 (s.BaseY + (if detached then win32Y + cropY else wy))
        if ownsRecord s hdr off && win32Sid <> 0 && w >= 24 && h >= 24 && w <= 4096 && h <= 4096 && pixOff >= rootlessHdrSize then
            let mutable idx = findSlotByWin32Sid s win32Sid
            if idx >= 0 && (s.Slots.[idx].Width <> w || s.Slots.[idx].Height <> h || s.Slots.[idx].Decorated <> isSsd) then
                ok <- destroySlot s idx
                idx <- -1
            if ok && idx < 0 then
                idx <- allocSlot s
                if idx >= 0 then
                    if not (createSlot s idx win32Sid role flags ownerCompSid wx wy dx dy w h cropX cropY win32X win32Y) then
                        idx <- -1
            elif ok && isSsd && (win32X <> s.Slots.[idx].Win32X || win32Y <> s.Slots.[idx].Win32Y) then
                // Only move SSD windows when Win32 itself moved them; never fight wm2 user drags.
                let slot = s.Slots.[idx]
                let deltaX = win32X - slot.Win32X
                let deltaY = win32Y - slot.Win32Y
                moveSlot s slot (max 0 (slot.CompX + deltaX)) (max 0 (slot.CompY + deltaY)) |> ignore
            elif ok && not isPopup && not isSsd && (dx <> s.Slots.[idx].CompX || dy <> s.Slots.[idx].CompY) then
                moveSlot s s.Slots.[idx] dx dy |> ignore
            if ok && idx >= 0 then
                let slot = s.Slots.[idx]
                slot.CropX <- cropX
                slot.CropY <- cropY
                slot.Win32X <- win32X
                slot.Win32Y <- win32Y
                if isSsd then
                    let th = titleHashOf hdr titleOff
                    if th <> 0 && th <> slot.TitleHash then
                        setSlotTitle s slot.CompSid hdr titleOff
                        slot.TitleHash <- th
                // Tear-free dirty-skip: only present when Win32 committed a new frame.
                if not slot.Direct && slot.Configured && (not slot.Presented || commitSeq <> slot.LastCommitSeq) then
                    let length = w * h * 4
                    let i = backBuffer s slot.Buffers length
                    if i < 0 then ok <- false
                    else
                        let handle = slot.Buffers.[i]
                        ok <- snapshotOffset section pixOff handle length &&
                              gpuQueueFrame s.Gpu slot.CompSid slot.Serial handle (w * 4) 0 0 0 0
                        if ok then
                            slot.Presented <- true
                            slot.LastCommitSeq <- commitSeq
        ei <- ei + 1
    ok && gpuClientAvailable s.Gpu

let private presentRootless (s: Client) (section: UmSection.Section) =
    if s.CloseRequested || s.HdrHandle = 0 || not (gpuClientAvailable s.Gpu) then false
    elif not (UmSection.copyOut section 0<bytes> s.HdrBuf (rootlessHdrSize * 1<bytes>)) then false
    else
        let hdr = s.HdrBuf
        let magic = kRd32 hdr 0<bytes>
        let rawCount = kRd32 hdr 4<bytes>
        if magic <> rootlessMagic || rawCount < 0 then false
        else
            let count = min rawCount rootlessMaxPacked
            let children = s.Children
            // Every client retires first, so a window changing its RenderRoot
            // is never on screen twice.
            let mutable ok = retireSlots s hdr count
            if ok then
                for child in children do retireSlots child hdr count |> ignore
                ok <- presentSlots s section hdr count
            // Losing the parent closes its children and releases the header.
            let mutable i = 0
            while i < children.Length && s.HdrHandle <> 0 && gpuClientAvailable s.Gpu do
                let child = children.[i]
                let shown = presentSlots child section hdr count
                if child.CloseRequested then s.CloseRequested <- true
                // A lost child is reaped below; it does not fail the desktop.
                if not shown && gpuClientAvailable child.Gpu then ok <- false
                i <- i + 1
            reapRoutes s
            ok && gpuClientAvailable s.Gpu

// A surface ID is an opaque nonzero uint32, so its high bit may be set.
let private childSlot (parent: Client) (child: Client) surfaceId width height =
    let idx = if surfaceId <> 0 then findSlotByWin32Sid child surfaceId else -1
    if idx < 0 || parent.CloseRequested || child.CloseRequested ||
       not (gpuClientAvailable parent.Gpu) || not (gpuClientAvailable child.Gpu) then -1
    else
        let slot = child.Slots.[idx]
        if slot.CompSid >= 0 && slot.Serial >= 0 && slot.Configured &&
           slot.Width = width && slot.Height = height then idx
        else -1

let childReady (parent: Client) (root: int) (surfaceId: int) (width: int) (height: int) : bool =
    let i = findChild parent root
    i >= 0 && childSlot parent parent.Children.[i] surfaceId width height >= 0

// Borrows a validated image or tightly packed BGRA buffer; the caller still
// releases it. True means that the compositor accepted this very frame.
let presentChild (parent: Client) (root: int) (surfaceId: int) (width: int) (height: int) (buffer: int) : bool =
    let i = findChild parent root
    if i < 0 || childSlot parent parent.Children.[i] surfaceId width height < 0 then false
    else
        let child = parent.Children.[i]
        let deadline = deadlineInMs 12000L<ms>
        // Drain staged snapshots first: the last reply must be for this frame.
        let drained = gpuFinishFrames child.Gpu deadline
        let idx = if drained then childSlot parent child surfaceId width height else -1
        let accepted =
            idx >= 0 &&
            gpuQueueFrame child.Gpu child.Slots.[idx].CompSid child.Slots.[idx].Serial buffer (width * 4) 0 0 width height &&
            gpuFinishFrames child.Gpu deadline && gpuFrameAccepted child.Gpu
        if accepted then
            let slot = child.Slots.[idx]
            slot.Direct <- true
            slot.Presented <- true
            releaseBuffers slot.Buffers
        reapRoutes parent
        accepted

// Relative motion is only for the focused window of the focused child, and
// only once that window shows directly rendered frames.
let private pointerSlot (parent: Client) (child: Client) surfaceId =
    let idx = if surfaceId <> 0 then findSlotByWin32Sid child surfaceId else -1
    if idx < 0 || child.Root <= 0 || parent.FocusRoot <> child.Root || child.FocusedSlot <> idx then -1
    else
        let slot = child.Slots.[idx]
        if slot.Direct && slot.Presented then childSlot parent child surfaceId slot.Width slot.Height else -1

let private pointerHeld (parent: Client) (child: Client) =
    let idx = if child.PointerSid >= 0 then pointerSlot parent child child.PointerSurface else -1
    idx >= 0 && child.Slots.[idx].CompSid = child.PointerSid && child.Slots.[idx].Serial = child.PointerSerial

// Drop captures whose window lost focus or changed. Call this between events:
// the input decoders must not wait for a reply themselves.
let internal settlePointers (parent: Client) =
    let mutable dropped = false
    for child in parent.Children do
        if child.PointerSid >= 0 && not (pointerHeld parent child) then
            dropPointer child |> ignore
            dropped <- true
    if dropped then reapRoutes parent

// 1 if the compositor granted the capture, otherwise 0.
let internal acquirePointer (parent: Client) (root: int) (surfaceId: int) : int =
    let i = findChild parent root
    if i < 0 || pointerSlot parent parent.Children.[i] surfaceId < 0 then 0
    else
        let child = parent.Children.[i]
        dropPointer child |> ignore
        let idx = pointerSlot parent child surfaceId
        let granted =
            idx >= 0 && gpuRelativePointer child.Gpu child.Slots.[idx].CompSid child.Slots.[idx].Serial 1 = 1
        if granted then
            child.PointerSurface <- surfaceId
            child.PointerSid <- child.Slots.[idx].CompSid
            child.PointerSerial <- child.Slots.[idx].Serial
        reapRoutes parent
        if granted then 1 else 0

// 0 is lost. Otherwise bit 28, with signed dx in bits 0..13 and dy in 14..27.
let internal pollPointer (parent: Client) (root: int) : int =
    let i = findChild parent root
    if i < 0 || parent.Children.[i].PointerSid < 0 then 0
    else
        let child = parent.Children.[i]
        let reply =
            if pointerHeld parent child then gpuRelativePointer child.Gpu child.PointerSid child.PointerSerial 2
            else 0
        if reply >>> 28 = 1 then reply
        else
            dropPointer child |> ignore
            reapRoutes parent
            0

let internal releasePointer (parent: Client) (root: int) : int =
    let i = findChild parent root
    if i < 0 then 0
    else
        let released = dropPointer parent.Children.[i]
        reapRoutes parent
        if released then 1 else 0

// Keep the section writer stopped until the B,G,R,X snapshot is complete.
let present (s: Client) (section: UmSection.Section) : bool =
    if s.Rootless then presentRootless s section
    else presentWith s (snapshot section)

// An owner which also services stopped user hosts must be able to wait
// for input independently of guest polls. The same consumer owns both.
// The tree covers the current children; rebuild it when routeEpoch changes.
let internal inputEvent (s: Client) consume =
    Wrap (s.Inputs, fun n -> consume (consumeInput s n))

let private initialFocus (s: Client) =
    let mutable focused = s.InitialFocus
    for child in s.Children do
        if child.InitialFocus then focused <- true
    focused

let internal takeInitialFocus (s: Client) =
    let focused = initialFocus s
    if s.InitialFocus then
        s.InitialFocus <- false
        s.FocusRoot <- 0
    for child in s.Children do
        if child.InitialFocus then
            child.InitialFocus <- false
            s.FocusRoot <- child.Root
            child.FocusEpoch <- child.FocusEpoch + 1L
    focused

// Positive while a window of this live child has the focus, otherwise 0. Every
// gain of the focus gives a new, larger value, so equal values mean that it
// was never lost in between. This reflects only the input consumed so far.
let internal focusEpoch (parent: Client) (root: int) : int64 =
    let i = if root > 0 && parent.FocusRoot = root && gpuClientAvailable parent.Gpu then findChild parent root else -1
    if i < 0 then 0L
    else
        let child = parent.Children.[i]
        // Any queued event may be an unprocessed focus loss, so it withholds authority.
        if child.FocusedSlot >= 0 && not parent.CloseRequested && not child.CloseRequested &&
           gpuClientAvailable child.Gpu && not (evtReady child.Events) then child.FocusEpoch
        else 0L

let private pages (buffers: int[]) length =
    let mutable total = 0
    for handle in buffers do
        if handle <> 0 then total <- total + (length + int pageBytes - 1) / int pageBytes
    total

let private lanePages (s: Client) =
    let mutable total = pages s.Buffers s.Length
    for slot in s.Slots do
        total <- total + pages slot.Buffers (slot.Width * slot.Height * 4)
    total

let internal snapshotPages (s: Client) =
    let mutable total = lanePages s
    for child in s.Children do total <- total + lanePages child
    total

let private pollInput (s: Client) wait deadline : RawInput =
    if (not s.Rootless && s.Sid < 0) || s.CloseRequested || not (gpuClientAvailable s.Gpu) then scalar -1
    elif takeInitialFocus s then scalar (focusTag ||| 1)
    else
        let mutable result = scalar 0
        let mutable ready = true
        let mutable count = 0
        while result.Scalar = 0 && ready && count < 16 do
            let n = if wait && count = 0 then syncUntil s.Inputs deadline else trySync s.Inputs
            if n = NOT_READY then ready <- false
            else result <- readInput s n
            count <- count + 1
        result

let pollUntil (s: Client) deadline = pollInput s true deadline
let inputReady (s: Client) =
    if initialFocus s || s.CloseRequested || (not s.Rootless && s.Sid < 0) || not (gpuClientAvailable s.Gpu) then Always 1
    else Readable s.Inputs
let tryPoll (s: Client) = pollInput s false deadlineNever

let reset (s: Client) : bool =
    detachChildren s
    if s.Rootless then destroyAllSlots s
    else destroySurface s && createSurface s

let retire (s: Client) : unit =
    detachChildren s
    if s.Rootless then destroyAllSlots s |> ignore
    else destroySurface s |> ignore
    releaseHdr s
    gpuClose s.Gpu
