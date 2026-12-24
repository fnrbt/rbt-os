module RawSurface

// One client is owned by a single worker. Only snapshots, never the source
// section or its mappings, go to the compositor.
type Client = private {
    Gpu: GpuClient
    Events: Event
    Width: int
    Height: int
    Stride: int
    Length: int
    mutable Sid: int
    mutable Serial: int
    mutable Configured: bool
    mutable Presented: bool
    mutable InitialFocus: bool
    mutable CloseRequested: bool
    mutable First: int
    mutable Second: int
}

// Scalar input ABI (high byte is the tag, zero is idle, -1 means lost):
// 01 key, 03 button: value in bits 16..17, evdev code in bits 0..15.
// 02 pointer: nonnegative x in bits 0..11, y in bits 12..23.
// 04 wheel: signed evdev vertical in bits 0..11, horizontal in bits 12..23.
// 05 focus: bit 0 is in/out; on out the reader releases all held input.
// 06 close: stop using this surface; reset or retire it.
let private keyTag = 0x01000000
let private pointerTag = 0x02000000
let private buttonTag = 0x03000000
let private wheelTag = 0x04000000
let private focusTag = 0x05000000
let private closeTag = 0x06000000

let private message size header =
    let m = msgAlloc size
    if m > 0 then compMsgInit (msgPayloadK m) header |> ignore
    m

let private clearSurface (s: Client) =
    s.Sid <- -1
    s.Serial <- -1
    s.Configured <- false
    s.Presented <- false
    s.InitialFocus <- false
    s.CloseRequested <- false
    if s.First <> 0 then bufRelease s.First
    if s.Second <> 0 then bufRelease s.Second
    s.First <- 0
    s.Second <- 0

let private disconnect (s: Client) =
    gpuClose s.Gpu
    clearSurface s

let private destroySurface (s: Client) =
    let mutable ok = gpuClientAvailable s.Gpu
    if ok && s.Sid >= 0 then
        let m = message COMP_SURF_DESTROY_SIZE COMP_SURF_DESTROY_HDR
        if m <= 0 then ok <- false
        else
            let mutable q = kStruct<CompSurfDestroy> (msgPayloadK m)
            q.Sid <- s.Sid
            q.Pad <- 0
            ok <- gpuCall s.Gpu m 0 = 1
    // If destroy could not complete, closing the lane reaps the window and
    // any references still owned by the compositor.
    if ok then clearSurface s else disconnect s
    ok

let private wheelBits (n: int64) = int (max (-2048L) (min 2047L n)) &&& 0xFFF

// The host can distinguish chords even if the modifier was pressed before
// focus arrived. Only Scalar crosses the guest ABI; key bits 18..23 stay zero.
[<Struct>]
type RawInput = { Scalar: int; Mods: int }

let private scalar word = { Scalar = word; Mods = 0 }

let private decodeEvent (s: Client) p n =
    if n < 12 || kRd32 p 8<bytes> <> s.Sid then scalar 0
    elif n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
        let q = kStruct<CompEvConfigure> p
        if q.Serial >= 0 && q.Serial >= s.Serial then
            if s.Serial < 0 then s.InitialFocus <- (q.States &&& COMP_ST_FOCUSED) <> 0
            s.Serial <- q.Serial
            s.Configured <- q.W = s.Width && q.H = s.Height
        scalar 0
    elif n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then scalar closeTag
    elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
        let q = kStruct<CompEvFocus> p
        if q.In = 0 || q.In = 1 then scalar (focusTag ||| q.In) else scalar 0
    elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
        let q = kStruct<CompEvKey> p
        if q.Code <= 0 || q.Code > 0xFFFF || q.Value < 0 || q.Value > 2 then scalar 0
        else { Scalar = keyTag ||| (q.Value <<< 16) ||| q.Code; Mods = q.Mods }
    elif n = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
        let q = kStruct<CompEvPointer> p
        let x = max 0 (min (s.Width - 1) (q.X >>> 8))
        let y = max 0 (min (s.Height - 1) (q.Y >>> 8))
        scalar (pointerTag ||| (y <<< 12) ||| x)
    elif n = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1 then
        let q = kStruct<CompEvButton> p
        if q.Code < 0x110 || q.Code > 0x114 || (q.Value <> 0 && q.Value <> 1) then scalar 0
        else scalar (buttonTag ||| (q.Value <<< 16) ||| q.Code)
    elif n = COMP_EV_AXIS_SIZE && compMsgOk p COMP_EV_AXIS_HDR = 1 then
        let q = kStruct<CompEvAxis> p
        // The compositor inverts vertical evdev direction, not horizontal.
        scalar (wheelTag ||| (wheelBits (int64 q.HWheel) <<< 12) ||| wheelBits (-(int64 q.Wheel)))
    else scalar 0

// Invalid record framing has no recoverable boundary. Likewise, if the
// pool could not materialize a record, losing a key-up is not safe to hide.
let private consumeEvent (s: Client) n =
    if n < 4 || n > 64 || (n &&& 3) <> 0 then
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

// A prefetched CLOSE may still be behind key events in a pager queue.
// Don't reject a final present before the guest has seen the close.
let private readInput (s: Client) n =
    let input = consumeEvent s n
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
    s.Configured && not s.CloseRequested

let private createSurface (s: Client) =
    let m = message COMP_SURF_CREATE_SIZE COMP_SURF_CREATE_HDR
    if m <= 0 then false
    else
        let mutable q = kStruct<CompSurfCreate> (msgPayloadK m)
        q.W <- s.Width
        q.H <- s.Height
        q.Flags <- COMP_F_OPAQUE ||| COMP_F_DECORATED
        q.X <- 96
        q.Y <- 96
        q.Pad <- 0
        s.Sid <- gpuCreateWindow s.Gpu m
        if s.Sid < 0 then false
        elif awaitConfigure s then true
        else
            destroySurface s |> ignore
            false

// Takes ownership of the worker's bound, event-capable GPU port, including
// on failure. The application desktop keeps this non-negotiating backing
// size fixed even when the compositor changes its outer viewport.
let openClient (port: GpuPort) (width: int) (height: int) : Client option =
    if width <= 0 || width > 4096 || height <= 0 || height > 4096 ||
       width * height * 4<bytes> > UmSection.maxSize then
        gpuClosePort port
        None
    else
        bufCapStrict ()
        let gpu = gpuOpen port
        if not (gpuClientAvailable gpu) then None
        else
            let s =
                { Gpu = gpu; Events = gpuClientEvents gpu; Width = width; Height = height
                  Stride = width * 4; Length = width * height * 4; Sid = -1; Serial = -1
                  Configured = false; Presented = false; InitialFocus = false; CloseRequested = false
                  First = 0; Second = 0 }
            if createSurface s then Some s
            else
                disconnect s
                None

let private backBuffer (s: Client) =
    if s.First = 0 then
        s.First <- bufAllocTry s.Length
        s.First
    elif bufRefs s.First = 1 then s.First
    elif s.Second = 0 then
        s.Second <- bufAllocTry s.Length
        s.Second
    elif bufRefs s.Second = 1 then s.Second
    else 0

let private snapshot section handle length =
    let mutable offset = 0
    let mutable ok = true
    while ok && offset < length do
        let count = min (length - offset) (bufSpan handle offset)
        ok <- count > 0 &&
              UmSection.copyOut section (offset * 1<bytes>) (bufAtPtr handle offset count) (count * 1<bytes>)
        offset <- offset + count
    ok

// Paint only into an unshared back buffer. Its slot (0 or 1) is stable until
// reset; retain drawing state per slot, never the handle or a pointer. Damage
// describes changes from the visible frame, not repairs to that older slot.
let presentDamageWith (s: Client) (struct (x, y, w, h)) paint =
    if not s.Configured || s.CloseRequested || not (gpuClientAvailable s.Gpu) then false
    else
        let handle = backBuffer s
        if handle = 0 then false
        else
            let m = message COMP_SURF_PRESENT_SIZE COMP_SURF_PRESENT_HDR
            if m <= 0 then false
            elif not (paint (if handle = s.First then 0 else 1) handle s.Length) then
                msgRelease m
                false
            else
                let mutable q = kStruct<CompSurfPresent> (msgPayloadK m)
                q.Sid <- s.Sid
                q.Stride <- s.Stride
                q.Buf <- int64 handle
                q.Fence <- 0L
                q.Fmt <- COMP_FMT_XRGB8888
                q.Serial <- s.Serial
                q.Dx <- x
                q.Dy <- y
                q.Dw <- w
                q.Dh <- h
                // The first frame completes window startup. Other clients
                // may still be creating their own surfaces and composing
                // the desktop. Keep the shorter deadline for live frames.
                let reply =
                    if s.Presented then gpuCall s.Gpu m handle
                    else gpuFirstPresent s.Gpu m handle
                if reply = 1 then s.Presented <- true
                elif not s.Presented then
                    putS "[GFX] first present sid="; putd s.Sid; putS " reply="; putd reply; nl ()
                if not (gpuClientAvailable s.Gpu) then disconnect s
                reply = 1

let presentWith (s: Client) paint =
    presentDamageWith s (struct (0, 0, 0, 0)) (fun _ -> paint)

// Keep the section writer stopped until the B,G,R,X snapshot is complete.
let present (s: Client) (section: UmSection.Section) : bool =
    presentWith s (snapshot section)

// An owner which also services stopped user hosts must be able to wait
// for input independently of guest polls. The same consumer owns both.
let internal inputEvent (s: Client) consume =
    Wrap (s.Events, fun n -> consume (consumeEvent s n))

let internal takeInitialFocus (s: Client) =
    let focused = s.InitialFocus
    s.InitialFocus <- false
    focused

let internal snapshotPages (s: Client) =
    let count = (if s.First = 0 then 0 else 1) + (if s.Second = 0 then 0 else 1)
    count * ((s.Length + int pageBytes - 1) / int pageBytes)

let poll (s: Client) : RawInput =
    if s.Sid < 0 || s.CloseRequested || not (gpuClientAvailable s.Gpu) then scalar -1
    elif takeInitialFocus s then scalar (focusTag ||| 1)
    else
        let mutable result = scalar 0
        let mutable ready = true
        let mutable count = 0
        while result.Scalar = 0 && ready && count < 16 do
            let n = if count = 0 then syncUntil s.Events (deadlineInMs 8L<ms>) else trySync s.Events
            if n = NOT_READY then ready <- false
            else result <- readInput s n
            count <- count + 1
        result

let reset (s: Client) : bool = destroySurface s && createSurface s

let retire (s: Client) : unit =
    destroySurface s |> ignore
    gpuClose s.Gpu
