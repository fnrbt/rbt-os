module WinSurface

let private maxWidth = 1600
let private maxHeight = 900
let private validSize w h = w > 0 && w <= maxWidth && h > 0 && h <= maxHeight
let private pagesOf (length: int<bytes>) = (length + pageBytes - 1<bytes>) / pageBytes
let private pagesFor w h = pagesOf (w * h * 4<bytes>)

// Matches user/win/win_protocol.h. The launcher maps a fresh RW/NX grant
// at this VA in each GUI root; neither its VA nor its frames are wire fields.
let grantBase : UserVa = umUserWindowBase + 0x2000000L<userva>
let grantPages = pagesFor maxWidth maxHeight

// The private clipboard mailbox of an opted-in launch, mapped on first use.
let clipboardBase : UserVa = umUserWindowBase + 0x2600000L<userva>
let clipboardPages = pagesOf 65536<bytes>

type private PixelGrant = { Token: int; Frames: KPtr[]; SharedBufs: int[] }

// Tiny zero-copy damage-rect + swap-token descriptor published over SPSC rbt_ring,
// eliminating 0x6b/0x1006b synchronous exchange-page copies and pixel-copy blits.
let surfaceRingDepth = 64
let surfaceRingMask = surfaceRingDepth - 1

[<Struct>]
type SurfaceSwapToken =
    { mutable Op: int
      mutable Token: int
      mutable SlotIdx: int
      mutable SwapSeq: int64
      mutable Dx: int
      mutable Dy: int
      mutable Dw: int
      mutable Dh: int }

type SurfaceRing =
    { Entries: SurfaceSwapToken[]
      mutable Head: uint32
      mutable Tail: uint32
      mutable Waiting: int
      Doorbell: unit -> unit
      mutable Doorbells: int64
      mutable RingPublishes: int64
      mutable ExchangePageCopies: int64 }

let createSurfaceRing (doorbell: unit -> unit) : SurfaceRing =
    { Entries = Array.zeroCreate surfaceRingDepth
      Head = 0u; Tail = 0u; Waiting = 0
      Doorbell = doorbell
      Doorbells = 0L; RingPublishes = 0L; ExchangePageCopies = 0L }

let surfaceRingEnqueue (ring: SurfaceRing) (token: int) (slotIdx: int) (swapSeq: int64) (dx: int) (dy: int) (dw: int) (dh: int) : bool =
    if ring.Head - ring.Tail >= uint32 surfaceRingDepth then false
    else
        let idx = int (ring.Head &&& uint32 surfaceRingMask)
        ring.Entries.[idx] <-
            { Op = 11; Token = token; SlotIdx = slotIdx; SwapSeq = swapSeq
              Dx = dx; Dy = dy; Dw = dw; Dh = dh }
        ring.Head <- ring.Head + 1u
        if ring.Waiting <> 0 then
            ring.Doorbells <- ring.Doorbells + 1L
            ring.Doorbell ()
        true

let private copyGrant (grant: PixelGrant) offset target length =
    let mutable src = offset
    let finish = offset + length
    while src < finish do
        let within = src % pageBytes
        let n = min (finish - src) (pageBytes - within)
        let frame = grant.Frames.[src / pageBytes]
        kCopyL (kAdd target (src - offset)) (kAdd frame within) (int64 n * 1L<bytes>)
        src <- src + n

type private SurfaceEventKind =
    | Empty = 0
    | Ignored = 1
    | Disconnected = 2
    | Configure = 3
    | Close = 5
    | FocusIn = 6
    | FocusOut = 7
    | Pointer = 8
    | Button = 9
    | Key = 10

[<Struct>]
type private SurfaceEvent =
    { Kind: SurfaceEventKind; X: int; Y: int; Code: int; Value: int; Mods: int; Stamp: int64<tsc> }

// Exists only if the compositor granted this launch a paste channel. The
// graphics client owns that channel, so closing the client revokes it.
type private Clipboard =
    { PasteClient: Paste.Client
      Live: unit -> bool
      MapMailbox: unit -> bool
      ReadMailbox: int -> int
      WriteMailbox: int -> int -> unit }

// The endpoint translator has no compositor handles. An offscreen consumer
// can exercise the same record decoder and page reader without compositor IPC.
type private Surface =
    { Clipboard: Clipboard option
      OpenWindow: int -> int -> bool -> bool
      Present: PixelGrant -> int64
      PresentSwap: PixelGrant -> int -> int -> int -> int -> int -> int64
      Render: PixelGrant -> int -> int64
      ReadEvent: unit -> SurfaceEvent
      HasPending: unit -> bool
      Ready: Event
      DestroyWindow: unit -> bool
      Dispose: unit -> unit }

let private event kind =
    { Kind = kind; X = 0; Y = 0; Code = 0; Value = 0; Mods = 0; Stamp = 0L<tsc> }

let private decodeEvent sid (p: KPtr) n =
    if n < 12 || kRd32 p 8<bytes> <> sid then event SurfaceEventKind.Ignored
    elif n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
        let q = kStruct<CompEvConfigure> p
        { Kind = SurfaceEventKind.Configure; X = q.W; Y = q.H; Code = q.Serial; Value = 0; Mods = 0; Stamp = 0L<tsc> }
    elif n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then
        event SurfaceEventKind.Close
    elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
        let q = kStruct<CompEvFocus> p
        match q.In with
        | 0 -> event SurfaceEventKind.FocusOut
        | 1 -> event SurfaceEventKind.FocusIn
        | _ -> event SurfaceEventKind.Ignored
    elif n = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
        let q = kStruct<CompEvPointer> p
        { Kind = SurfaceEventKind.Pointer; X = q.X >>> 8; Y = q.Y >>> 8; Code = 0; Value = 0; Mods = 0; Stamp = 0L<tsc> }
    elif n = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1 then
        let q = kStruct<CompEvButton> p
        let button = q.Code - 0x110
        if button < 0 || button > 1 || q.Value < 0 || q.Value > 1 then event SurfaceEventKind.Ignored
        else
            { Kind = SurfaceEventKind.Button; X = 0; Y = 0; Mods = 0
              Code = button; Value = q.Value; Stamp = q.Tsc * 1L<tsc> }
    elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
        let q = kStruct<CompEvKey> p
        if q.Value < 0 || q.Value > 2 then event SurfaceEventKind.Ignored
        else { Kind = SurfaceEventKind.Key; X = 0; Y = 0; Code = q.Code; Value = q.Value; Mods = q.Mods; Stamp = 0L<tsc> }
    else event SurfaceEventKind.Ignored

module private CompositorSurface =
    let private backingPoolSlots = 3

    type State =
        { Client: GpuClient; Events: Event
          mutable Sid: int; mutable Serial: int
          mutable ViewW: int; mutable ViewH: int
          BackingPool: int[]
          mutable BackingLen: int
          mutable Peeked: SurfaceEvent option
          mutable ActiveFrontSlot: int
          mutable SwapSeq: int64
          mutable ZeroCopyFlips: int64
          mutable PixelCopyBlits: int64 }

    let private releasePool s =
        for i = 0 to s.BackingPool.Length - 1 do
            let h = s.BackingPool.[i]
            if h > 0 then
                bufRelease h
                s.BackingPool.[i] <- 0
        s.BackingLen <- 0

    let private message size hdr =
        let m = msgAlloc size
        if m > 0 then compMsgInit (msgPayloadK m) hdr |> ignore
        m

    let private dispose s =
        releasePool s
        gpuClose s.Client
        s.Sid <- -1

    let private openWindow s w h resizable =
        if not (gpuClientAvailable s.Client) then false
        else
            let flags = COMP_F_OPAQUE ||| COMP_F_DECORATED ||| (if resizable then COMP_F_RESIZABLE else 0)
            let sid = createWindow s.Client w h flags 96 96 false
            if sid < 0 then false
            else
                s.Sid <- sid
                s.Serial <- 0
                s.ViewW <- w
                s.ViewH <- h
                true

    let private destroyWindow s =
        releasePool s
        let ok = gpuDestroyWindow s.Client s.Sid
        // If the RPC failed, closure of the lane reaps any surviving surface.
        if ok then s.Sid <- -1 else dispose s
        ok

    let private copyPixels grant buf dstOff srcOff length =
        let mutable copied = 0<bytes>
        while copied < length do
            let dst = int (dstOff + copied)
            let n = min (length - copied) (bufSpan buf dst * 1<bytes>)
            copyGrant grant (srcOff + copied) (bufAtK (bufH buf) dst (int n)) n
            copied <- copied + n

    // Reuse an idle backing buffer from the 3-slot pool (bufRefs h = 1 means the
    // compositor already released its reference), eliminating 8.29 MB/frame allocs!
    let private acquireBacking s (length: int) : int * bool =
        if s.BackingLen <> length then releasePool s
        let mutable found = 0
        let mutable emptySlot = -1
        let mutable i = 0
        while found = 0 && i < s.BackingPool.Length do
            let h = s.BackingPool.[i]
            if h > 0 && bufRefs h = 1 then found <- h
            elif h = 0 && emptySlot < 0 then emptySlot <- i
            i <- i + 1
        if found > 0 then found, true
        else
            let h = bufAllocTry length
            if h > 0 && emptySlot >= 0 then
                s.BackingPool.[emptySlot] <- h
                s.BackingLen <- length
                h, true
            else h, false

    // The guest thread is stopped. Snapshot its grant straight into a reused
    // compositor backing buffer, never lending writable guest pages.
    let private viewBuffer s grant (stride: int<bytes>) : int * bool =
        let length = stride * s.ViewH
        let handle, pooled = acquireBacking s (int length)
        if handle <> 0 then copyPixels grant handle 0<bytes> 0<bytes> length
        handle, pooled

    let private queueDamageWithOwnership s started handle dx dy dw dh releaseAfter =
        if handle = 0 then -1L
        else
            let stride = s.ViewW * 4
            let accepted = gpuQueueFrame s.Client s.Sid s.Serial handle stride dx dy dw dh
            let elapsed = nowUs () - started
            if releaseAfter then bufRelease handle
            if not accepted then -1L
            else
                putS "[WIN] present accepted bytes="
                putd (stride * s.ViewH)
                putS " service_us="
                putd (int elapsed)
                nl ()
                1L

    let private queueWithOwnership s started handle releaseAfter =
        queueDamageWithOwnership s started handle 0 0 0 0 releaseAfter

    let private queue s started handle = queueWithOwnership s started handle true

    // Zero-copy shared Prism surface flip: software Win32 apps draw directly into
    // double-buffered shared surface memory (grant.SharedBufs.[slotIdx]) and publish
    // only a tiny damage rect (dx, dy, dw, dh) + swap token — 0 pixel-copy blits!
    let private presentSwap s (grant: PixelGrant) slotIdx dx dy dw dh =
        if not (gpuClientAvailable s.Client) then -1L
        elif dx < 0 || dy < 0 || dw < 0 || dh < 0 || dx + dw > s.ViewW || dy + dh > s.ViewH then -1L
        else
            let started = nowUs ()
            let sharedHandle =
                if slotIdx >= 0 && slotIdx < grant.SharedBufs.Length then grant.SharedBufs.[slotIdx]
                else 0
            if sharedHandle > 0 then
                s.ActiveFrontSlot <- slotIdx
                s.SwapSeq <- s.SwapSeq + 1L
                s.ZeroCopyFlips <- s.ZeroCopyFlips + 1L
                queueDamageWithOwnership s started sharedHandle dx dy dw dh false
            else
                // Fallback for legacy unmapped raw KPtr[] grants (still pooled, no alloc)
                let handle, pooled = viewBuffer s grant (s.ViewW * 4<bytes>)
                s.PixelCopyBlits <- s.PixelCopyBlits + 1L
                queueDamageWithOwnership s started handle dx dy dw dh (not pooled)

    let private present s grant =
        if grant.SharedBufs.Length > 0 && grant.SharedBufs.[0] > 0 then
            let nextSlot = (s.ActiveFrontSlot + 1) % grant.SharedBufs.Length
            let slot = if grant.SharedBufs.[nextSlot] > 0 then nextSlot else 0
            presentSwap s grant slot 0 0 s.ViewW s.ViewH
        elif not (gpuClientAvailable s.Client) then -1L
        else
            let started = nowUs ()
            let handle, pooled = viewBuffer s grant (s.ViewW * 4<bytes>)
            s.PixelCopyBlits <- s.PixelCopyBlits + 1L
            queueWithOwnership s started handle (not pooled)

    // An image buffer is four bytes of transferred authority, not pixels: it
    // is never read or copied here, only checked and passed on.
    // Queueing alone may only stage the frame, so hold the guest's Present until
    // the compositor has taken it: one image in flight per surface. The reply
    // follows its flush attempt but does not prove that the flush reached the
    // display. Only the reply lane is drained; input events stay queued.
    let private queueImage s started image =
        let queued =
            vgpuImageFits image s.ViewW s.ViewH &&
            gpuQueueFrame s.Client s.Sid s.Serial image (s.ViewW * 4) 0 0 0 0
        bufRelease image
        // A timeout or closed lane retires the client; a superseded frame
        // completes the wait but is not accepted.
        let accepted =
            queued && gpuFinishFrames s.Client (deadlineInMs 12000L<ms>) && gpuFrameAccepted s.Client
        let elapsed = nowUs () - started
        if not accepted then -1L
        else
            putS "[WIN] image queued w="
            putd s.ViewW
            putS " h="
            putd s.ViewH
            putS " service_us="
            putd (int elapsed)
            nl ()
            1L

    // One synchronous submission in flight per lane. Only opaque command
    // bytes cross to the renderer; submit borrows them, and every buffer
    // that wait returns is ours to release.
    let private render s (port: Render.Port option) grant length =
        match port with
        | Some lane when gpuClientAvailable s.Client ->
            let started = nowUs ()
            let h = bufAllocTry length
            if h = 0 then -1L
            else
                copyPixels grant h 0<bytes> 0<bytes> (length * 1<bytes>)
                let commands = bufFreeze h
                if commands = noFrozenBuf then
                    bufRelease h
                    -1L
                else
                    let serial = Render.submit lane commands
                    bufFrozenRelease commands
                    if serial <= 0 then -1L
                    else
                        let struct (kind, result) = Render.wait lane serial
                        // A readback must be a present of exactly the negotiated view.
                        if kind = 1 && result > 0 && Render.readbackFits result s.ViewW s.ViewH then queue s started result
                        elif kind = 2 && result > 0 then queueImage s started result
                        else
                            if result > 0 then bufRelease result
                            // Completed without a frame: nothing to present.
                            if kind = 3 && result = 0 then 1L else -1L
        | _ -> -1L

    let private configure s (e: SurfaceEvent) =
        let w = e.X
        let h = e.Y
        if validSize w h &&
           (e.Code <> s.Serial || w <> s.ViewW || h <> s.ViewH) then
            s.Serial <- e.Code
            s.ViewW <- w
            s.ViewH <- h
            e
        else event SurfaceEventKind.Ignored

    let private readEventRaw s =
        if not (gpuClientAvailable s.Client) then event SurfaceEventKind.Disconnected
        else
            let n = trySync s.Events
            if n = NOT_READY then event SurfaceEventKind.Empty
            elif n = GPU_FRAME_RELEASED then event SurfaceEventKind.Ignored
            elif n = ENDPOINT_CLOSED then event SurfaceEventKind.Disconnected
            else
                let m = gpuClientReadEvent s.Client n
                if m <= 0 then event SurfaceEventKind.Ignored
                else
                    let e = decodeEvent s.Sid (msgPayloadK m) (msgSize m)
                    msgRelease m
                    if e.Kind = SurfaceEventKind.Configure then configure s e else e

    let private readEvent s =
        match s.Peeked with
        | Some e ->
            s.Peeked <- None
            e
        | None -> readEventRaw s

    let private hasPending s =
        match s.Peeked with
        | Some _ -> true
        | None ->
            let mutable tries = 8
            let mutable pending = false
            while tries > 0 && not pending do
                tries <- tries - 1
                let e = readEventRaw s
                if e.Kind = SurfaceEventKind.Empty then tries <- 0
                elif e.Kind <> SurfaceEventKind.Ignored then
                    s.Peeked <- Some e
                    pending <- true
            pending

    // Without a paste channel the mailbox grant is never even created.
    let private clipboard client (mailbox: unit -> struct (KPtr[] * (int -> bool))) =
        match gpuPaste client with
        | None -> None
        | Some channel ->
            let struct (frames, ensure) = mailbox ()
            let page = int pageBytes
            Some { PasteClient = channel
                   Live = (fun () -> gpuClientAvailable client)
                   MapMailbox = (fun () -> ensure clipboardPages)
                   ReadMailbox = (fun offset -> kRd8 frames.[offset / page] ((offset % page) * 1<bytes>))
                   WriteMailbox = (fun offset value -> kWr8 frames.[offset / page] ((offset % page) * 1<bytes>) value) }

    let create port renderer mailbox =
        let client = gpuOpen port
        let s =
            { Client = client; Events = gpuFrameEvents client; Sid = -1; Serial = 0
              ViewW = 0; ViewH = 0; BackingPool = Array.zeroCreate backingPoolSlots; BackingLen = 0
              Peeked = None
              ActiveFrontSlot = 0; SwapSeq = 0L; ZeroCopyFlips = 0L; PixelCopyBlits = 0L }
        { Clipboard = clipboard client mailbox
          OpenWindow = openWindow s; Present = present s; PresentSwap = presentSwap s; Render = render s renderer
          ReadEvent = (fun () -> readEvent s); HasPending = (fun () -> hasPending s)
          DestroyWindow = (fun () -> destroyWindow s)
          Ready = Readable s.Events
          Dispose = (fun () -> dispose s) }

// US Windows virtual keys for the ordinary PC set-1 scan codes (the
// corresponding evdev codes are identical). Extended keys use E0 scans.
[<Immutable>]
let private vkByScan = [|
    0;    0x1B; 0x31; 0x32; 0x33; 0x34; 0x35; 0x36; 0x37; 0x38; 0x39; 0x30; 0xBD; 0xBB; 0x08; 0x09
    0x51; 0x57; 0x45; 0x52; 0x54; 0x59; 0x55; 0x49; 0x4F; 0x50; 0xDB; 0xDD; 0x0D; 0x11; 0x41; 0x53
    0x44; 0x46; 0x47; 0x48; 0x4A; 0x4B; 0x4C; 0xBA; 0xDE; 0xC0; 0x10; 0xDC; 0x5A; 0x58; 0x43; 0x56
    0x42; 0x4E; 0x4D; 0xBC; 0xBE; 0xBF; 0x10; 0x6A; 0x12; 0x20; 0x14; 0x70; 0x71; 0x72; 0x73; 0x74
    0x75; 0x76; 0x77; 0x78; 0x79; 0x90; 0x91; 0x67; 0x68; 0x69; 0x6D; 0x64; 0x65; 0x66; 0x6B; 0x61
    0x62; 0x63; 0x60; 0x6E
|]

let private winKey code =
    if code > 0 && code < vkByScan.Length then
        struct (vkByScan.[code], (if code = 69 then 0x145 else code)) // Num Lock is extended.
    else
        // Scan bit 8 represents the E0 prefix and becomes lParam bit 24.
        match code with
        | 86 -> struct (0xE2, 0x56) // OEM_102
        | 87 -> struct (0x7A, 0x57)
        | 88 -> struct (0x7B, 0x58)
        | 96 -> struct (0x0D, 0x11C) // Keypad Enter
        | 97 -> struct (0x11, 0x11D) // Right Ctrl
        | 98 -> struct (0x6F, 0x135) // Keypad Divide
        | 99 -> struct (0x2C, 0x137) // Print Screen
        | 100 -> struct (0x12, 0x138) // Right Alt
        | 102 -> struct (0x24, 0x147) // Home
        | 103 -> struct (0x26, 0x148) // Up
        | 104 -> struct (0x21, 0x149) // Page Up
        | 105 -> struct (0x25, 0x14B) // Left
        | 106 -> struct (0x27, 0x14D) // Right
        | 107 -> struct (0x23, 0x14F) // End
        | 108 -> struct (0x28, 0x150) // Down
        | 109 -> struct (0x22, 0x151) // Page Down
        | 110 -> struct (0x2D, 0x152) // Insert
        | 111 -> struct (0x2E, 0x153) // Delete
        | 113 -> struct (0xAD, 0x120) // Mute
        | 114 -> struct (0xAE, 0x12E) // Volume Down
        | 115 -> struct (0xAF, 0x130) // Volume Up
        | 119 -> struct (0x13, 0x45) // Pause
        | 125 -> struct (0x5B, 0x15B) // Left Windows
        | 126 -> struct (0x5C, 0x15C) // Right Windows
        | 127 -> struct (0x5D, 0x15D) // Application menu
        | 194 -> struct (0x87, 0x76) // F24
        | _ when code >= 183 && code <= 193 -> struct (0x7C + code - 183, 0x64 + code - 183)
        | _ -> struct (0, 0)

type State = private {
    Surface: Surface; Grant: PixelGrant; mutable Open: bool; mutable Retired: bool; mutable Paint: bool
    EnsurePages: int -> bool; mutable Width: int; mutable Height: int
    // Command bytes granted by WinReserveGpu since this window opened.
    mutable Reserved: int
    Keys: int[]; mutable Focused: bool; mutable AltMenuTap: bool
    // The host consumed the current V press as a paste; the guest never saw it.
    mutable PasteHeld: bool
    mutable MouseX: int; mutable MouseY: int; mutable Buttons: int
    mutable ClickButton: int; mutable ClickX: int; mutable ClickY: int; mutable ClickAt: int64<tsc>
    mutable StatusPage: KPtr }

let private withSurface surface token frames ensure =
    { Surface = surface; Grant = { Token = token; Frames = frames; SharedBufs = Array.zeroCreate 0 }
      EnsurePages = ensure; Width = 0; Height = 0; Reserved = 0
      Open = false; Retired = false; Paint = false
      Keys = Array.zeroCreate (194 / 32 + 1); Focused = false; AltMenuTap = false
      PasteHeld = false
      MouseX = -1; MouseY = -1; Buttons = 0
      ClickButton = 0; ClickX = 0; ClickY = 0; ClickAt = 0L<tsc>
      StatusPage = kptrNull }

let private withSharedSurface surface token frames sharedBufs ensure =
    { Surface = surface; Grant = { Token = token; Frames = frames; SharedBufs = sharedBufs }
      EnsurePages = ensure; Width = 0; Height = 0; Reserved = 0
      Open = false; Retired = false; Paint = false
      Keys = Array.zeroCreate (194 / 32 + 1); Focused = false; AltMenuTap = false
      PasteHeld = false
      MouseX = -1; MouseY = -1; Buttons = 0
      ClickButton = 0; ClickX = 0; ClickY = 0; ClickAt = 0L<tsc>
      StatusPage = kptrNull }

let create (port: GpuPort) renderer token frames ensure mailbox =
    withSurface (CompositorSurface.create port renderer mailbox) token frames ensure

/// Bind this window session to the process's mapped RO status page so Prism/compositor
/// events atomically update `win32_msg_seq` for zero-syscall empty PeekMessageW polls.
let bindStatusPage state (statusPage: KPtr) =
    state.StatusPage <- statusPage
    if state.Paint || state.Retired then ClockPage.notifyWin32Msg statusPage

/// Synchronize the mapped RO status page with any newly arrived Prism/compositor events.
let syncStatus state =
    if state.StatusPage <> kptrNull && state.Open then
        if state.Paint || state.Retired || state.Surface.HasPending () then
            ClockPage.notifyWin32Msg state.StatusPage

/// Create a zero-copy double-buffered shared Prism surface backed directly by
/// `sharedBufs` (2+ BufH handles shared with the guest): software draws directly
/// into the shared back buffer and publishes via SPSC SurfaceRing with 0 blits.
let createShared (port: GpuPort) renderer token frames (sharedBufs: int[]) ensure mailbox =
    withSharedSurface (CompositorSurface.create port renderer mailbox) token frames sharedBufs ensure

/// Drain all pending zero-copy damage-rect + swap-token publishes from `ring`
/// without any 0x6b/0x1006b synchronous exchange-page copy.
let drainSurfaceRing (state: State) (ring: SurfaceRing) : int =
    let mutable published = 0
    while not state.Retired && state.Open && ring.Tail <> ring.Head do
        let idx = int (ring.Tail &&& uint32 surfaceRingMask)
        let entry = ring.Entries.[idx]
        ring.Tail <- ring.Tail + 1u
        if entry.Token = state.Grant.Token && entry.Dx >= 0 && entry.Dy >= 0
           && entry.Dw >= 0 && entry.Dh >= 0
           && entry.Dx + entry.Dw <= state.Width && entry.Dy + entry.Dh <= state.Height then
            if state.Surface.PresentSwap state.Grant entry.SlotIdx entry.Dx entry.Dy entry.Dw entry.Dh = 1L then
                ring.RingPublishes <- ring.RingPublishes + 1L
                published <- published + 1
    published

let retire state =
    if not state.Retired then
        state.Retired <- true
        state.Open <- false
        ClockPage.notifyWin32Msg state.StatusPage
        state.Surface.Dispose ()

let private resetInput state =
    state.Focused <- false
    state.AltMenuTap <- false
    state.PasteHeld <- false
    state.MouseX <- -1
    state.MouseY <- -1
    state.Buttons <- 0
    state.ClickButton <- 0
    for i = 0 to state.Keys.Length - 1 do state.Keys.[i] <- 0

// WinPoll: bits 63:32 lParam, bits 31:16 wParam, bits 15:0 Win32 message.
// Legacy paint/focus/close/pointer replies are
// unchanged. USER32 derives mouse MK_* flags and applies CS_DBLCLKS.
let private mouseMessage state message =
    let lParam = (int64 state.MouseX &&& 0xFFFFL) ||| ((int64 state.MouseY &&& 0xFFFFL) <<< 16)
    (lParam <<< 32) ||| message

let private inClient state =
    state.MouseX >= 0 && state.MouseX < state.Width && state.MouseY >= 0 && state.MouseY < state.Height

// Default Win32 settings: strictly within 500 ms and half of a 4x4 box.
let private doubleClickInterval () =
    usToCycles 500000L<us>

let private buttonMessage state (e: SurfaceEvent) =
    let bit = 1 <<< e.Code
    let down = 0x201L + 3L * int64 e.Code // WM_LBUTTONDOWN / WM_RBUTTONDOWN
    let held = (state.Buttons &&& bit) <> 0
    if e.Value = 0 then
        if not held then 0L
        else
            state.Buttons <- state.Buttons &&& (~~~bit)
            mouseMessage state (down + 1L)
    elif held || (state.Buttons = 0 && not (inClient state)) then 0L
    else
        state.Buttons <- state.Buttons ||| bit
        let doubleClick =
            if state.ClickButton <> bit || abs (state.MouseX - state.ClickX) >= 2 ||
               abs (state.MouseY - state.ClickY) >= 2 then false
            else
                let delta = e.Stamp - state.ClickAt
                delta >= 0L<tsc> && delta < doubleClickInterval ()
        if doubleClick then
            state.ClickButton <- 0
            mouseMessage state (down + 2L)
        else
            state.ClickButton <- bit
            state.ClickX <- state.MouseX
            state.ClickY <- state.MouseY
            state.ClickAt <- e.Stamp
            mouseMessage state down

// True if this V event belongs to a host paste: a fresh Ctrl+V press without
// Shift, Alt or Meta, or its repeats and release, even if Ctrl came up first.
let private pasteStroke state vk (e: SurfaceEvent) =
    if vk <> 0x56 || Option.isNone state.Surface.Clipboard then false
    elif e.Value = 1 then
        let held = (state.Keys.[e.Code >>> 5] &&& (1 <<< (e.Code &&& 31))) <> 0
        state.PasteHeld <- not held && (e.Mods &&& 0x11) <> 0 && (e.Mods &&& 0xEE) = 0
        state.PasteHeld
    else
        let consumed = state.PasteHeld
        if e.Value = 0 then state.PasteHeld <- false
        consumed

// WM_PASTE once the trusted chooser delivers, otherwise 0: a cancelled or
// failed paste is consumed and never reaches the guest as a key.
let private paste state =
    match state.Surface.Clipboard with
    | None -> 0L
    | Some board ->
        let deadline = deadlineInMs 60000L<ms>
        let wait () =
            syncUntil Never (deadlineInMs 20L<ms>) |> ignore
            board.Live () && not (deadlinePassed deadline)
        WinClipboard.paste board.PasteClient board.MapMailbox board.WriteMailbox wait

let private keyMessage state (e: SurfaceEvent) =
    let struct (vk, scan) = winKey e.Code
    if vk = 0 then 0L
    elif pasteStroke state vk e then (if e.Value = 1 then paste state else 0L)
    else
        let word = e.Code >>> 5
        let bit = 1 <<< (e.Code &&& 31)
        let keys = state.Keys.[word]
        let held = (keys &&& bit) <> 0
        let up = e.Value = 0
        if not held && e.Value <> 1 then 0L
        else
            state.Keys.[word] <- if up then keys &&& (~~~bit) else keys ||| bit
            let alt = (e.Mods &&& 0x44) <> 0
            let ctrl = (e.Mods &&& 0x11) <> 0
            let menu = vk = 0x12
            let system = vk = 0x79 || (alt && not ctrl) || (menu && state.AltMenuTap) // F10 or Alt
            if system then state.AltMenuTap <- menu && not up
            let message = (if system then 0x104L else 0x100L) + (if up then 1L else 0L)
            let lParam = 1L ||| (int64 scan <<< 16) ||| (if alt then 0x20000000L else 0L) |||
                         (if held then 0x40000000L else 0L) ||| (if up then 0x80000000L else 0L)
            (lParam <<< 32) ||| (int64 vk <<< 16) ||| message

let private poll state =
    if state.Paint then
        state.Paint <- false
        15L // WM_PAINT immediately after create, independent of the GPU event queue.
    else
        let mutable reply = 0L
        let mutable remaining = 32
        while remaining > 0 && reply = 0L do
            remaining <- remaining - 1
            let e = state.Surface.ReadEvent ()
            match e.Kind with
            | SurfaceEventKind.Empty -> remaining <- 0
            | SurfaceEventKind.Disconnected -> retire state; reply <- -1L
            | SurfaceEventKind.Configure ->
                if not (validSize e.X e.Y && state.EnsurePages (pagesFor e.X e.Y)) then
                    retire state
                    reply <- -1L
                else
                    state.Width <- e.X
                    state.Height <- e.Y
                    reply <- (int64 e.Y <<< 48) ||| (int64 e.X <<< 32) ||| 5L // WM_SIZE
            | SurfaceEventKind.Close -> reply <- 16L // WM_CLOSE
            | SurfaceEventKind.FocusIn ->
                state.Focused <- true
                reply <- 7L // WM_SETFOCUS
            | SurfaceEventKind.FocusOut ->
                resetInput state
                reply <- 8L // WM_KILLFOCUS
            | SurfaceEventKind.Pointer when state.Focused ->
                state.MouseX <- e.X
                state.MouseY <- e.Y
                if state.Buttons <> 0 || inClient state then
                    reply <- mouseMessage state 0x200L // WM_MOUSEMOVE
            | SurfaceEventKind.Button when state.Focused -> reply <- buttonMessage state e
            | SurfaceEventKind.Key when state.Focused -> reply <- keyMessage state e
            | _ -> ()
        reply

let private dispatch state op hwnd a b c d e reserved : int64 =
    if state.Retired || reserved <> 0 then -1L
    elif op = 1 then
        if state.Open || hwnd <> 0 || not (validSize a b) || (c <> 0 && c <> 1) || d <> 0 || e <> 0 then -1L
        elif not (state.EnsurePages (pagesFor a b) && state.Surface.OpenWindow a b (c = 1)) then -1L
        else
            state.Width <- a
            state.Height <- b
            state.Reserved <- 0
            state.Open <- true
            state.Paint <- true
            resetInput state
            ClockPage.notifyWin32Msg state.StatusPage
            putS "[WIN] created hwnd=1\n"
            (int64 state.Grant.Token <<< 32) ||| 1L
    elif not state.Open || hwnd <> 1 then -1L
    elif op = 7 || op = 8 then
        if a <> state.Grant.Token || not (Render.validEnvelopeLength b) || c <> 0 || d <> 0 || e <> 0 then -1L
        elif op = 7 then
            // Read only the current view or what the guest explicitly reserved.
            if b > max (state.Width * state.Height * 4) state.Reserved then -1L
            else state.Surface.Render state.Grant b
        elif not (state.EnsurePages (pagesOf (b * 1<bytes>))) then -1L
        else
            state.Reserved <- max state.Reserved b
            1L
    elif op = 3 then
        // Only the current negotiated extent is readable, even after a shrink.
        let stride = state.Width * 4<bytes>
        if a <> state.Grant.Token || b <> 0 || c <> int (stride * state.Height) ||
           d <> int stride || e <> COMP_FMT_XRGB8888 then -1L
        else state.Surface.Present state.Grant
    elif op = 11 then
        // Zero-copy damage-rect + swap-slot present (a=token, b=slotIdx, c=dx|(dy<<16), d=dw|(dh<<16), e=0).
        if a <> state.Grant.Token || e <> 0 then -1L
        else
            let dx = c &&& 0xFFFF
            let dy = (c >>> 16) &&& 0xFFFF
            let dw = d &&& 0xFFFF
            let dh = (d >>> 16) &&& 0xFFFF
            if dx < 0 || dy < 0 || dw < 0 || dh < 0 || dx + dw > state.Width || dy + dh > state.Height then -1L
            else state.Surface.PresentSwap state.Grant b dx dy dw dh
    elif op = 9 || op = 10 then
        // Map the mailbox or offer from it. No request can ask for a paste.
        match state.Surface.Clipboard with
        | Some board when state.Focused && board.Live () ->
            WinClipboard.dispatch board.PasteClient board.MapMailbox board.ReadMailbox op a b c d e reserved
        | _ -> -1L
    elif b <> 0 || c <> 0 || d <> 0 || e <> 0 then -1L
    elif op = 4 && a >= -1 then
        let deadline = if a < 0 then deadlineNever else deadlineInMs (int64 a * 1L<ms>)
        let mutable value = poll state
        while value = 0L && a <> 0 && not (deadlinePassed deadline) && syncUntil state.Surface.Ready deadline <> NOT_READY do
            value <- poll state
        if value = 0L && not state.Paint && not state.Retired && not (state.Surface.HasPending ()) then
            ClockPage.clearWin32Pending state.StatusPage
        elif value <> 0L || state.Paint || state.Retired then
            ClockPage.notifyWin32Msg state.StatusPage
        value
    elif a <> 0 then -1L
    elif op = 6 then int64 (nowMs ())
    elif op = 5 then
        let closed = state.Surface.DestroyWindow ()
        state.Open <- false
        state.Reserved <- 0
        resetInput state
        ClockPage.notifyWin32Msg state.StatusPage
        if closed then
            putS "[WIN] closed hwnd=1\n"
            1L
        else -1L
    else -1L

let request state (record: KPtr) (size: int<bytes>) : int64 =
    if size <> 32<bytes> || kIsNull record then -1L
    else
        let op = kRd32 record 0<bytes>
        let reply =
            dispatch state op (kRd32 record 4<bytes>)
                (kRd32 record 8<bytes>) (kRd32 record 12<bytes>) (kRd32 record 16<bytes>)
                (kRd32 record 20<bytes>) (kRd32 record 24<bytes>) (kRd32 record 28<bytes>)
        let message = reply &&& 0xFFFFL
        if op = 4 && (message = 0x201L || message = 0x203L) then
            putS "[WIN] click hwnd=1 x="
            putd state.MouseX
            putS " y="
            putd state.MouseY
            nl ()
        reply

// Exercise the request and compositor record decoders, and the page reader
// across a split page and the bottom-right pixel of distinct grants.
let checkOffscreen () =
    let width, height = 320, 200
    let strideBytes = width * 4<bytes>
    let grantSize = strideBytes * height
    let grantPages = pagesFor width height
    let ensure n = n <= grantPages
    let page = pageAllocK ()
    let left = Array.init grantPages (fun _ -> pageAllocK ())
    let right = Array.init grantPages (fun _ -> pageAllocK ())
    let ok =
        if kIsNull page || Array.exists kIsNull left || Array.exists kIsNull right then false
        else
            let across = pageBytes - 4<bytes>
            let tail = (grantSize - 4<bytes>) % pageBytes
            let seed (frames: KPtr[]) a b c =
                kWr32 frames.[0] across a
                kWr32 frames.[1] 0<bytes> b
                kWr32 frames.[grantPages - 1] tail c
            seed left 0x00123456 0x00765432 0x0043a1c9
            seed right 0x00df6932 0x004dc27a 0x00e94327

            let empty = struct (0, 0, 0)
            let mutable displayedLeft = empty
            let mutable displayedRight = empty
            let mutable disposed = 0
            let mutable rendered = 0
            let mutable renderedTail = 0
            let payload = kAdd page 32<bytes>
            let sid = 17
            let mutable eventBytes = 0
            let read () =
                let n = eventBytes
                eventBytes <- 0
                if n = 0 then event SurfaceEventKind.Empty
                else decodeEvent sid payload n
            let target viewW viewH display readEvent =
                { Clipboard = None
                  OpenWindow = (fun w h _ -> w = viewW && h = viewH)
                  Present = (fun grant ->
                      copyGrant grant across page 8<bytes>
                      copyGrant grant (grantSize - 4<bytes>) (kAdd page 8<bytes>) 4<bytes>
                      display (struct (kRd32 page 0<bytes>, kRd32 page 4<bytes>, kRd32 page 8<bytes>))
                      1L)
                  PresentSwap = (fun _ _ _ _ _ _ -> 1L)
                  Render = (fun grant length ->
                      copyGrant grant ((length - 4) * 1<bytes>) page 4<bytes>
                      rendered <- length
                      renderedTail <- kRd32 page 0<bytes>
                      1L)
                  ReadEvent = readEvent
                  HasPending = (fun () -> eventBytes <> 0)
                  Ready = Never
                  DestroyWindow = (fun () -> true)
                  Dispose = (fun () -> disposed <- disposed + 1) }
            let a = withSurface (target width height (fun value -> displayedLeft <- value) read) 41 left ensure
            let b = withSurface (target width height (fun value -> displayedRight <- value) (fun () -> event SurfaceEventKind.Empty)) 42 right ensure
            // A 5120-byte view whose page supply the checks control.
            let mutable available = 2
            let mutable asked = 0
            let supply n =
                asked <- n
                n <= available
            let small = withSurface (target 40 32 (fun _ -> ()) read) 43 left supply
            let p = kAdd page (pageBytes - 32<bytes>)
            kZero p 32<bytes>
            kWr32 p 0<bytes> 1
            kWr32 p 8<bytes> width
            kWr32 p 12<bytes> height
            let openOk = dispatch a 1 0 (maxWidth + 1) 1 0 0 0 0 = -1L &&
                         dispatch a 1 0 1 (maxHeight + 1) 0 0 0 0 = -1L &&
                         request a p 31<bytes> = -1L && request a p 33<bytes> = -1L &&
                         request a p 32<bytes> = ((41L <<< 32) ||| 1L) &&
                         request b p 32<bytes> = ((42L <<< 32) ||| 1L)
            let send s op = dispatch s op 1 0 0 0 0 0 0
            let present s token off length stride fmt =
                kWr32 p 0<bytes> 3
                kWr32 p 4<bytes> 1
                kWr32 p 8<bytes> token
                kWr32 p 12<bytes> off
                kWr32 p 16<bytes> length
                kWr32 p 20<bytes> stride
                kWr32 p 24<bytes> fmt
                request s p 32<bytes>
            let submit s token = present s token 0 (int grantSize) (int strideBytes) COMP_FMT_XRGB8888
            let resize s w h =
                let mutable q = kStruct<CompEvConfigure> (compMsgInit payload COMP_EV_CONFIGURE_HDR)
                q.Sid <- sid
                q.W <- w
                q.H <- h
                eventBytes <- COMP_EV_CONFIGURE_SIZE
                send s 4
            let shrink () = resize a 240 160 = 0x00A000F000000005L && submit a 41 = -1L
            let gpu s op token length = dispatch s op 1 token length 0 0 0 0
            let refused s op token length =
                rendered <- 0
                gpu s op token length = -1L && rendered = 0
            let accepted s token length = gpu s 7 token length = 1L && rendered = length
            let openSmall () = dispatch small 1 0 40 32 0 0 0 0 = ((43L <<< 32) ||| 1L)
            // Grants are per window: neither client can name the other's token.
            let gpuGrantsOk () =
                accepted a 41 (int grantSize) && renderedTail = 0x0043a1c9 &&
                accepted b 42 (int grantSize) && renderedTail = 0x00e94327 &&
                refused a 7 42 28 && refused b 7 41 28 && refused a 8 42 28 && refused b 8 41 28 &&
                refused a 7 41 (int grantSize + 4)
            let gpuBoundsOk () =
                refused small 7 43 28 && refused small 8 43 28 && openSmall () &&
                refused small 7 43 24 && refused small 7 43 30 && refused small 7 43 (-4) &&
                accepted small 43 28 && accepted small 43 5120 && refused small 7 43 5124 &&
                // Malformed reservations never reach the page supply.
                asked = 2 && refused small 8 41 8192 && refused small 8 43 24 && refused small 8 43 8190 &&
                refused small 8 43 4194308 && dispatch small 8 2 43 8192 0 0 0 0 = -1L &&
                dispatch small 8 1 43 8192 1 0 0 0 = -1L && dispatch small 8 1 43 8192 0 1 0 0 = -1L &&
                dispatch small 8 1 43 8192 0 0 1 0 = -1L && dispatch small 8 1 43 8192 0 0 0 1 = -1L &&
                refused small 7 43 8192 &&
                // A failed grant adds no authority and leaves the window usable.
                refused small 8 43 8196 && asked = 3 && refused small 7 43 8196 && accepted small 43 5120 &&
                gpu small 8 43 8192 = 1L && accepted small 43 8192 && refused small 7 43 8196 &&
                refused small 8 43 8196 && accepted small 43 8192
            let gpuGrowthOk () =
                available <- 3
                gpu small 8 43 8196 = 1L && accepted small 43 8196 && refused small 7 43 8200 &&
                gpu small 8 43 28 = 1L && accepted small 43 8196 && // a smaller request keeps the rest
                send small 5 = 1L && refused small 7 43 28 && refused small 8 43 28 &&
                // Closing drops the reservation; the view then follows each resize.
                openSmall () && refused small 7 43 8192 && accepted small 43 5120 && send small 4 = 15L &&
                resize small 64 48 = 0x0030004000000005L && accepted small 43 12288 && refused small 7 43 12292 &&
                resize small 8 8 = 0x0008000800000005L && accepted small 43 256 && refused small 7 43 260
            let gpuMaximumOk () =
                available <- 1024
                gpu small 8 43 4194304 = 1L && asked = 1024 && refused small 7 43 4194308
            // Real buffer metadata decides whether a readback is a 40x32 frame.
            let readbackOk () =
                let h = bufAllocTry 5120
                if h = 0 then false
                else
                    let fits w h1 = Render.readbackFits h w h1
                    let generic = fits 40 32 || fits 0 0 // same length, no extent
                    bufMetaSet h 0 40
                    bufMetaSet h 1 32
                    let exact = fits 40 32
                    let reshaped = fits 32 40 || fits 80 16 || fits 40 31 // the first two have the same area
                    bufMetaSet h 1 33
                    let wrongLength = fits 40 33 // the metadata matches but the bytes do not
                    bufRelease h
                    exact && not generic && not reshaped && not wrongLength
            let focus surface value =
                let mutable q = kStruct<CompEvFocus> (compMsgInit payload COMP_EV_FOCUS_HDR)
                q.Sid <- surface
                q.In <- value
                eventBytes <- COMP_EV_FOCUS_SIZE
                send a 4
            let pointer x y =
                let mutable q = kStruct<CompEvPointer> (compMsgInit payload COMP_EV_POINTER_HDR)
                q.Sid <- sid
                q.X <- (x <<< 8) + 127
                q.Y <- y <<< 8
                eventBytes <- COMP_EV_POINTER_SIZE
                send a 4
            let button code value (at: int64<tsc>) =
                let mutable q = kStruct<CompEvButton> (compMsgInit payload COMP_EV_BUTTON_HDR)
                q.Sid <- sid
                q.Code <- code
                q.Value <- value
                q.Tsc <- int64 at
                eventBytes <- COMP_EV_BUTTON_SIZE
                send a 4
            let key code value mods =
                let mutable q = kStruct<CompEvKey> (compMsgInit payload COMP_EV_KEY_HDR)
                q.Sid <- sid
                q.Code <- code
                q.Value <- value
                q.Mods <- mods
                eventBytes <- COMP_EV_KEY_SIZE
                // Exercise the guest's exact WinPoll record for keyboard input.
                kZero p 32<bytes>
                kWr32 p 0<bytes> 4
                kWr32 p 4<bytes> 1
                request a p 32<bytes>
            let close () =
                let mutable q = kStruct<CompEvClose> (compMsgInit payload COMP_EV_CLOSE_HDR)
                q.Sid <- sid
                eventBytes <- COMP_EV_CLOSE_SIZE
                send a 4
            let inputOk () =
                let t0 = 10L<tsc>
                let nearly = t0 + doubleClickInterval () - 1L<tsc>
                let atLimit = nearly + doubleClickInterval ()
                focus (sid + 1) 1 = 0L && key 2 1 0 = 0L &&
                focus sid 1 = 7L && send b 4 = 0L &&
                key 2 1 0 = 0x0002000100310100L && key 2 2 0 = 0x4002000100310100L &&
                key 2 0 0 = 0xC002000100310101L &&
                key 82 1 0 = 0x0052000100600100L &&
                key 111 1 0 = 0x01530001002E0100L &&
                key 100 1 0x40 = 0x2138000100120104L &&
                key 100 0 0 = 0xC138000100120105L &&
                key 56 1 0x04 = 0x2038000100120104L &&
                key 30 1 0x04 = 0x201E000100410104L &&
                key 29 1 0x05 = 0x201D000100110100L &&
                pointer 17 29 = 0x001D001100000200L &&
                button 0x111 1 t0 = 0x001D001100000204L &&
                button 0x111 0 t0 = 0x001D001100000205L &&
                pointer 18 29 = 0x001D001200000200L &&
                button 0x111 1 nearly = 0x001D001200000206L &&
                button 0x111 0 nearly = 0x001D001200000205L &&
                button 0x111 1 nearly = 0x001D001200000204L &&
                button 0x111 0 nearly = 0x001D001200000205L &&
                button 0x111 1 atLimit = 0x001D001200000204L &&
                button 0x111 0 atLimit = 0x001D001200000205L &&
                pointer 20 29 = 0x001D001400000200L &&
                button 0x111 1 atLimit = 0x001D001400000204L &&
                pointer 321 31 = 0x001F014100000200L &&
                button 0x111 0 atLimit = 0x001F014100000205L &&
                pointer 17 29 = 0x001D001100000200L &&
                button 0x110 1 atLimit = 0x001D001100000201L &&
                button 0x110 0 atLimit = 0x001D001100000202L &&
                button 0x110 1 atLimit = 0x001D001100000203L &&
                button 0x110 0 atLimit = 0x001D001100000202L &&
                button 0x110 1 atLimit = 0x001D001100000201L &&
                focus sid 0 = 8L && focus sid 1 = 7L &&
                button 0x110 0 atLimit = 0L && key 82 0 0 = 0L && key 56 0 0 = 0L &&
                key 82 1 0 = 0x0052000100600100L &&
                pointer 17 29 = 0x001D001100000200L &&
                button 0x110 1 atLimit = 0x001D001100000201L
            let zeroCopySurfaceOk () =
                let mutable zcFlips = 0L
                let mutable zcPixelBlits = 0L
                let mutable lastSlot = -1
                let mutable lastDx = -1
                let mutable lastDy = -1
                let mutable lastDw = -1
                let mutable lastDh = -1
                let mutable bells = 0
                let sharedTarget =
                    { Clipboard = None
                      OpenWindow = (fun w h _ -> w = width && h = height)
                      Present = (fun _ ->
                          zcPixelBlits <- zcPixelBlits + 1L
                          1L)
                      PresentSwap = (fun grant slotIdx dx dy dw dh ->
                          if slotIdx >= 0 && slotIdx < grant.SharedBufs.Length && grant.SharedBufs.[slotIdx] > 0 then
                              zcFlips <- zcFlips + 1L
                              lastSlot <- slotIdx
                              lastDx <- dx; lastDy <- dy; lastDw <- dw; lastDh <- dh
                              1L
                          else -1L)
                      Render = (fun _ _ -> 1L)
                      ReadEvent = (fun () -> event SurfaceEventKind.Empty)
                      HasPending = (fun () -> false)
                      Ready = Never
                      DestroyWindow = (fun () -> true)
                      Dispose = (fun () -> ()) }
                let doubleBufs = [| 101; 102 |]
                let sharedWin = withSharedSurface sharedTarget 77 left doubleBufs ensure
                let ring = createSurfaceRing (fun () -> bells <- bells + 1)
                let opened = dispatch sharedWin 1 0 width height 0 0 0 0 = ((77L <<< 32) ||| 1L)
                // Publish 2 frames while consumer is awake (0 doorbells), then 1 with consumer parked (1 doorbell)
                let q1 = surfaceRingEnqueue ring 77 0 1L 16 24 120 80
                let q2 = surfaceRingEnqueue ring 77 1 2L 0 0 width height
                let bellsBeforePark = bells
                ring.Waiting <- 1
                let q3 = surfaceRingEnqueue ring 77 0 3L 8 12 64 48
                let drained = drainSurfaceRing sharedWin ring
                // Also verify op=11 zero-copy damage swap works with 0 pixel blits
                let op11Ok = dispatch sharedWin 11 1 77 1 (4 ||| (6 <<< 16)) (32 ||| (16 <<< 16)) 0 0 = 1L
                retire sharedWin
                opened && q1 && q2 && q3 && bellsBeforePark = 0 && bells = 1 && drained = 3 && op11Ok &&
                zcFlips = 4L && zcPixelBlits = 0L && ring.RingPublishes = 3L && ring.ExchangePageCopies = 0L &&
                lastSlot = 1 && lastDx = 4 && lastDy = 6 && lastDw = 32 && lastDh = 16
            let ok =
                openOk && send a 4 = 15L && send b 4 = 15L && send a 2 = -1L &&
                submit a 42 = -1L && submit b 41 = -1L &&
                present a 41 4 (int grantSize) (int strideBytes) COMP_FMT_XRGB8888 = -1L &&
                present a 41 0 2147483647 (int strideBytes) COMP_FMT_XRGB8888 = -1L &&
                present a 41 0 (int grantSize) (int strideBytes + 4) COMP_FMT_XRGB8888 = -1L &&
                present a 41 0 (int grantSize) (int strideBytes) 0 = -1L &&
                displayedLeft = empty && displayedRight = empty &&
                submit a 41 = 1L && displayedLeft = struct (0x00123456, 0x00765432, 0x0043a1c9) &&
                displayedRight = empty && gpuGrantsOk () && gpuBoundsOk () && gpuGrowthOk () && gpuMaximumOk () &&
                readbackOk () && zeroCopySurfaceOk () &&
                inputOk () && shrink () && close () = 16L && send a 5 = 1L && submit a 41 = -1L &&
                submit b 42 = 1L && displayedRight = struct (0x00df6932, 0x004dc27a, 0x00e94327)
            retire a
            retire b
            retire small
            ok && disposed = 3
    if not (kIsNull page) then pageFreeK page
    for frame in left do if not (kIsNull frame) then pageFreeK frame
    for frame in right do if not (kIsNull frame) then pageFreeK frame
    ok
