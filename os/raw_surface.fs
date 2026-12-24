module RawSurface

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
    mutable First: int
    mutable Second: int
}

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
    Rootless: bool
    BaseX: int
    BaseY: int
    VirtualW: int
    VirtualH: int
    Slots: RootlessSlot[]
    mutable HdrHandle: int
    HdrBuf: KPtr
    mutable FocusedSlot: int
}

let private rootlessMagic = 0x524C4632
let private rootlessMaxSlots = 4
let private rootlessHdrSize = 4096
let private rootlessWinOff = 64
let private rootlessWinStride = 96
let private rootlessRolePopup = 2
let private rootlessFlagSsd = 2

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

let private newSlot () =
    { Win32Sid = 0; CompSid = -1; Serial = -1; Configured = false; Presented = false
      LastCommitSeq = -1; Decorated = false; TitleHash = 0; CropX = 0; CropY = 0
      Win32X = 0; Win32Y = 0; CompX = 0; CompY = 0; Width = 0; Height = 0
      First = 0; Second = 0 }

let private message size header =
    let m = msgAlloc size
    if m > 0 then compMsgInit (msgPayloadK m) header |> ignore
    m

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
    if slot.First <> 0 then bufRelease slot.First
    if slot.Second <> 0 then bufRelease slot.Second
    slot.First <- 0
    slot.Second <- 0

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
    for i = 0 to s.Slots.Length - 1 do
        clearSlot s.Slots.[i]
    s.FocusedSlot <- -1

let private releaseHdr (s: Client) =
    if s.HdrHandle <> 0 then
        bufRelease s.HdrHandle
        s.HdrHandle <- 0

let private disconnect (s: Client) =
    gpuClose s.Gpu
    clearSurface s
    releaseHdr s

let private destroyCompSid (s: Client) compSid =
    let mutable ok = gpuClientAvailable s.Gpu
    if ok && compSid >= 0 then
        let m = message COMP_SURF_DESTROY_SIZE COMP_SURF_DESTROY_HDR
        if m <= 0 then ok <- false
        else
            let mutable q = kStruct<CompSurfDestroy> (msgPayloadK m)
            q.Sid <- compSid
            q.Pad <- 0
            ok <- gpuCall s.Gpu m 0 = 1
    ok

let private destroySurface (s: Client) =
    let ok = destroyCompSid s s.Sid
    // If destroy could not complete, closing the lane reaps the window and
    // any references still owned by the compositor.
    if ok then clearSurface s else disconnect s
    ok

let private destroySlot (s: Client) idx =
    let slot = s.Slots.[idx]
    let compSid = slot.CompSid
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
        let m = message COMP_SURF_SET_TITLE_SIZE COMP_SURF_SET_TITLE_HDR
        if m > 0 then
            let payload = msgPayloadK m
            let mutable q = kStruct<CompSurfSetTitle> payload
            q.Sid <- compSid
            q.Len <- len
            q.T0 <- 0L
            q.T1 <- 0L
            q.T2 <- 0L
            q.T3 <- 0L
            q.T4 <- 0L
            let mutable i = 0
            while i < len do
                let b = kRd8 hdr ((titleOff + i) * 1<bytes>)
                kWr8 payload ((16 + i) * 1<bytes>) b
                i <- i + 1
            gpuCall s.Gpu m 0 |> ignore

let private wheelBits (n: int64) = int (max (-2048L) (min 2047L n)) &&& 0xFFF

// The host can distinguish chords even if the modifier was pressed before
// focus arrived. Only Scalar crosses the guest ABI; key bits 18..23 stay zero.
[<Struct>]
type RawInput = { Scalar: int; Mods: int }

let private scalar word = { Scalar = word; Mods = 0 }

let private decodeEvent (s: Client) p n =
    if n < 12 then scalar 0
    else
        let evSid = kRd32 p 8<bytes>
        if not s.Rootless then
            if evSid <> s.Sid then scalar 0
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
                scalar (wheelTag ||| (wheelBits (int64 q.HWheel) <<< 12) ||| wheelBits (-(int64 q.Wheel)))
            else scalar 0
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
                        slot.Serial <- q.Serial
                        slot.Configured <- q.W = slot.Width && q.H = slot.Height
                    scalar 0
                elif n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then scalar closeTag
                elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
                    let q = kStruct<CompEvFocus> p
                    if q.In = 1 then
                        s.FocusedSlot <- idx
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
                    let lx = q.X >>> 8
                    let ly = q.Y >>> 8
                    let vx = max 0 (min (s.VirtualW - 1) (slot.Win32X + slot.CropX + lx))
                    let vy = max 0 (min (s.VirtualH - 1) (slot.Win32Y + slot.CropY + ly))
                    scalar (pointerTag ||| (vy <<< 12) ||| vx)
                elif n = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1 then
                    let q = kStruct<CompEvButton> p
                    if q.Code < 0x110 || q.Code > 0x114 || (q.Value <> 0 && q.Value <> 1) then scalar 0
                    else scalar (buttonTag ||| (q.Value <<< 16) ||| q.Code)
                elif n = COMP_EV_AXIS_SIZE && compMsgOk p COMP_EV_AXIS_HDR = 1 then
                    let q = kStruct<CompEvAxis> p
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
                  First = 0; Second = 0
                  Rootless = false; BaseX = 0; BaseY = 0; VirtualW = width; VirtualH = height
                  Slots = [||]; HdrHandle = 0; HdrBuf = kptrNull; FocusedSlot = -1 }
            if createSurface s then Some s
            else
                disconnect s
                None

let openRootlessClient (port: GpuPort) (baseX: int) (baseY: int) (virtualW: int) (virtualH: int) : Client option =
    if virtualW <= 0 || virtualW > 4096 || virtualH <= 0 || virtualH > 4096 then
        gpuClosePort port
        None
    else
        bufCapStrict ()
        let gpu = gpuOpen port
        if not (gpuClientAvailable gpu) then None
        else
            let hdr = bufAllocTry rootlessHdrSize
            if hdr = 0 then
                gpuClose gpu
                None
            else
                let slots = Array.init rootlessMaxSlots (fun _ -> newSlot ())
                let s =
                    { Gpu = gpu; Events = gpuClientEvents gpu; Width = virtualW; Height = virtualH
                      Stride = virtualW * 4; Length = virtualW * virtualH * 4; Sid = -1; Serial = -1
                      Configured = true; Presented = false; InitialFocus = false; CloseRequested = false
                      First = 0; Second = 0
                      Rootless = true; BaseX = baseX; BaseY = baseY; VirtualW = virtualW; VirtualH = virtualH
                      Slots = slots; HdrHandle = hdr; HdrBuf = bufAtPtr hdr 0 rootlessHdrSize; FocusedSlot = -1 }
                Some s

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

let private slotBackBuffer (slot: RootlessSlot) length =
    if slot.First = 0 then
        slot.First <- bufAllocTry length
        slot.First
    elif bufRefs slot.First = 1 then slot.First
    elif slot.Second = 0 then
        slot.Second <- bufAllocTry length
        slot.Second
    elif bufRefs slot.Second = 1 then slot.Second
    else 0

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

let private moveSlot (s: Client) (slot: RootlessSlot) dx dy =
    let m = message COMP_SURF_MOVE_SIZE COMP_SURF_MOVE_HDR
    if m <= 0 then false
    else
        let mutable q = kStruct<CompSurfMove> (msgPayloadK m)
        q.Sid <- slot.CompSid
        q.X <- dx
        q.Y <- dy
        q.Pad <- 0
        let ok = gpuCall s.Gpu m 0 = 1
        if ok then
            slot.CompX <- dx
            slot.CompY <- dy
        ok

let private createSlot (s: Client) idx win32Sid role flags ownerCompSid wx wy dx dy w h cropX cropY win32X win32Y =
    let m = message COMP_SURF_CREATE_SIZE COMP_SURF_CREATE_HDR
    if m <= 0 then false
    else
        let isSsd = (flags &&& rootlessFlagSsd) <> 0
        let isPopup = (role = rootlessRolePopup)
        let mutable q = kStruct<CompSurfCreate> (msgPayloadK m)
        q.W <- w
        q.H <- h
        q.Flags <- COMP_F_OPAQUE ||| (if isSsd then COMP_F_DECORATED else 0) ||| (if isPopup then COMP_F_NO_FOCUS else 0)
        q.X <- if isPopup && ownerCompSid > 0 then wx else dx
        q.Y <- if isPopup && ownerCompSid > 0 then wy else dy
        q.Pad <- if isPopup && ownerCompSid > 0 then ownerCompSid else -1
        let compSid = gpuCreateWindow s.Gpu m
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
            if awaitSlotConfigure s idx then true
            else
                destroySlot s idx |> ignore
                false

let private presentRootless (s: Client) (section: UmSection.Section) =
    if s.CloseRequested || s.HdrHandle = 0 || not (gpuClientAvailable s.Gpu) then false
    elif not (UmSection.copyOut section 0<bytes> s.HdrBuf (rootlessHdrSize * 1<bytes>)) then false
    else
        let magic = kRd32 s.HdrBuf 0<bytes>
        let rawCount = kRd32 s.HdrBuf 4<bytes>
        if magic <> rootlessMagic || rawCount < 0 then false
        else
            let count = min rawCount rootlessMaxSlots
            let mutable ok = true
            // Remove any native compositor window whose Win32 HWND vanished or hid.
            let mutable si = 0
            while ok && si < s.Slots.Length do
                let wsid = s.Slots.[si].Win32Sid
                if wsid <> 0 then
                    let mutable alive = false
                    let mutable ei = 0
                    while not alive && ei < count do
                        if kRd32 s.HdrBuf ((rootlessWinOff + ei * rootlessWinStride) * 1<bytes>) = wsid then
                            alive <- true
                        ei <- ei + 1
                    if not alive then
                        ok <- destroySlot s si
                si <- si + 1
            // Create, title, move/resize, and present each visible Win32 surface from its committed buffer.
            let mutable ei = 0
            while ok && ei < count do
                let off = rootlessWinOff + ei * rootlessWinStride
                let win32Sid = kRd32 s.HdrBuf (off * 1<bytes>)
                let ownerWin32Sid = kRd32 s.HdrBuf ((off + 4) * 1<bytes>)
                let role = kRd32 s.HdrBuf ((off + 8) * 1<bytes>)
                let wx = kRd32 s.HdrBuf ((off + 16) * 1<bytes>)
                let wy = kRd32 s.HdrBuf ((off + 20) * 1<bytes>)
                let w = kRd32 s.HdrBuf ((off + 24) * 1<bytes>)
                let h = kRd32 s.HdrBuf ((off + 28) * 1<bytes>)
                let pixOff = kRd32 s.HdrBuf ((off + 32) * 1<bytes>)
                let flags = kRd32 s.HdrBuf ((off + 36) * 1<bytes>)
                let commitSeq = kRd32 s.HdrBuf ((off + 40) * 1<bytes>)
                let cropX = kRd32 s.HdrBuf ((off + 44) * 1<bytes>)
                let cropY = kRd32 s.HdrBuf ((off + 48) * 1<bytes>)
                let win32X = kRd32 s.HdrBuf ((off + 52) * 1<bytes>)
                let win32Y = kRd32 s.HdrBuf ((off + 56) * 1<bytes>)
                let titleOff = off + 64
                let isSsd = (flags &&& rootlessFlagSsd) <> 0
                let isPopup = (role = rootlessRolePopup)
                let dx = max 0 (s.BaseX + wx)
                let dy = max 0 (s.BaseY + wy)
                let ownerIdx = if ownerWin32Sid <> 0 then findSlotByWin32Sid s ownerWin32Sid else -1
                let ownerCompSid = if ownerIdx >= 0 then s.Slots.[ownerIdx].CompSid else 0
                if win32Sid <> 0 && w >= 24 && h >= 24 && w <= 4096 && h <= 4096 && pixOff >= rootlessHdrSize then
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
                            let th = titleHashOf s.HdrBuf titleOff
                            if th <> 0 && th <> slot.TitleHash then
                                setSlotTitle s slot.CompSid s.HdrBuf titleOff
                                slot.TitleHash <- th
                        // Tear-free dirty-skip: only present when Win32 committed a new frame.
                        if slot.Configured && (not slot.Presented || commitSeq <> slot.LastCommitSeq) then
                            let length = w * h * 4
                            let handle = slotBackBuffer slot length
                            if handle <> 0 then
                                let m = message COMP_SURF_PRESENT_SIZE COMP_SURF_PRESENT_HDR
                                if m > 0 then
                                    if snapshotOffset section pixOff handle length then
                                        let mutable q = kStruct<CompSurfPresent> (msgPayloadK m)
                                        q.Sid <- slot.CompSid
                                        q.Stride <- w * 4
                                        q.Buf <- int64 handle
                                        q.Fence <- 0L
                                        q.Fmt <- COMP_FMT_XRGB8888
                                        q.Serial <- slot.Serial
                                        q.Dx <- 0
                                        q.Dy <- 0
                                        q.Dw <- 0
                                        q.Dh <- 0
                                        let reply =
                                            if slot.Presented then gpuCall s.Gpu m handle
                                            else gpuFirstPresent s.Gpu m handle
                                        if reply = 1 then
                                            slot.Presented <- true
                                            slot.LastCommitSeq <- commitSeq
                                        if not (gpuClientAvailable s.Gpu) then
                                            disconnect s
                                            ok <- false
                                    else
                                        msgRelease m
                ei <- ei + 1
            ok && gpuClientAvailable s.Gpu

// Keep the section writer stopped until the B,G,R,X snapshot is complete.
let present (s: Client) (section: UmSection.Section) : bool =
    if s.Rootless then presentRootless s section
    else presentWith s (snapshot section)

// An owner which also services stopped user hosts must be able to wait
// for input independently of guest polls. The same consumer owns both.
let internal inputEvent (s: Client) consume =
    Wrap (s.Events, fun n -> consume (consumeEvent s n))

let internal takeInitialFocus (s: Client) =
    let focused = s.InitialFocus
    s.InitialFocus <- false
    focused

let internal snapshotPages (s: Client) =
    if not s.Rootless then
        let count = (if s.First = 0 then 0 else 1) + (if s.Second = 0 then 0 else 1)
        count * ((s.Length + int pageBytes - 1) / int pageBytes)
    else
        let mutable total = 0
        for i = 0 to s.Slots.Length - 1 do
            let slot = s.Slots.[i]
            let pages = if slot.Width > 0 && slot.Height > 0 then (slot.Width * slot.Height * 4 + int pageBytes - 1) / int pageBytes else 0
            if slot.First <> 0 then total <- total + pages
            if slot.Second <> 0 then total <- total + pages
        total

let poll (s: Client) : RawInput =
    if (not s.Rootless && s.Sid < 0) || s.CloseRequested || not (gpuClientAvailable s.Gpu) then scalar -1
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

let reset (s: Client) : bool =
    if s.Rootless then destroyAllSlots s
    else destroySurface s && createSurface s

let retire (s: Client) : unit =
    if s.Rootless then destroyAllSlots s |> ignore
    else destroySurface s |> ignore
    releaseHdr s
    gpuClose s.Gpu
