module PkgAppHost

// ============================================================================
// Generic RBP1 dynamic .rbo graphical app host.
//
// Zero app-specific knowledge: loads any TrustedManagedRbo RBP1 bundle
// resolved from Packages/1, creates an isolated moving GC heap, maps its
// handed-in GpuPort window (RawSurface) and virtualized ProfileStore/1
// capability, and drives the guest's Init / Paint / Input / Click ABI.
// ============================================================================

open Units
open Base
open Page
open Ipc
open Proc

let private pack (op: int) (payload: int64) = (int64 op <<< 56) ||| (payload &&& 0x00FFFFFFFFFFFFFFL)

[<Literal>]
let entryName = "__managed_v1_app_pkg_1"
[<Literal>]
let magic = 0x31504252 // "RBP1"
let maxBytes = ManagedLink.singleBytes
[<Literal>]
let semispace = 16 * 1024 * 1024

[<Literal>]
let private opInit = 1
[<Literal>]
let private opPaint = 2
[<Literal>]
let private opClick = 3
[<Literal>]
let private opStoreResult = 4
[<Literal>]
let private opFace = 5 // ShellWire.Face's page and replies, before Init only
[<Literal>]
let private opInput = 6
[<Literal>]
let private opTick = 7 // only for an app with a render session
[<Literal>]
let private opText = 8 // one WindowWire word at +0, only its reply comes back
[<Literal>]
let private opGlyphs = 9 // only for an app that opted in with opText
[<Literal>]
let private opResize = 10 // see acceptsSize; only for an app without a render session
[<Literal>]
let private RenderBytes = 262144 // most that one Render/1 envelope may take
[<Literal>]
let private BtnLeftDown = 0x03010110

/// Time between two frames of a rendered app, and the least that is left for input
/// after a slow one.
let private framePeriod = 33333L<us>
let private inputShare = 8000L<us>

type Image =
    private
        { Grant: FrozenBuf
          Base: int64
          Entry: int
          Literals: int
          LiteralSize: int
          Initializers: int[] }

let release (img: Image) =
    if img.Grant <> noFrozenBuf then bufFrozenRelease img.Grant

let plan (bytes: byte[]) =
    let length = bytes.Length
    let word = Rbo.wordAt bytes
    if length < 16 || length > maxBytes || word 0 <> magic then None
    else
        let guest = word 4
        let stubs = word 8
        let runtime = word 12
        if guest <= 0 || stubs <= 0 || runtime <= 0 ||
           int64 guest + int64 stubs + int64 runtime <> int64 length - 16L then None
        else
            ManagedLink.prepareSingle entryName bytes 16 [| guest; stubs; runtime |]

let private loadBytes (bytes: byte[]) : Image option =
    match plan bytes with
    | None -> None
    | Some p ->
        let layout = p.Layout
        let h = bufAllocPrivate (layout.Size * 1<bytes>)
        if h = 0 then None
        else
            let code = if bufIsContig h = 1 then int64 (bufAddrPtr h) else 0L
            let grant = if code <> 0L && ManagedLink.link p code code then bufFreeze h else noFrozenBuf
            if grant = noFrozenBuf then
                bufRelease h
                None
            else
                Some { Grant = grant
                       Base = code
                       Entry = layout.Entry
                       Literals = layout.Literals
                       LiteralSize = layout.LiteralSize
                       Initializers = layout.Initializers }

let loadTrusted (rbo: TrustedRbo) : Image option =
    match rboReadBytes rbo with
    | None -> None
    | Some bytes -> loadBytes bytes

let private callGuest (img: Image) (heap: ManagedWindow) (word: int64) : int64 =
    match rtManagedCall heap (img.Base + int64 img.Entry) word with
    | Some res -> res
    | None -> failwith "pkg-app guest exception"

// Init, Input and Click may yield one block request at a time: high word 2=read,
// 3=write or 4=flush, low word logical block (zero for flush). The only
// transfer address is the host's page, published at Init +88. Resume with
// StoreResult(1|0); a final 1 means initialized or repaint, 0 means neither.
let private dispatch (package: string) img heap store blocks page word =
    let mutable result = callGuest img heap word
    if result = 0L || result = 1L then result
    elif not (ProfileServices.beginBlocks store) then
        callGuest img heap (pack opStoreResult 0L) |> ignore
        -1L
    else
        let mutable remaining = 4096
        while remaining > 0 && result <> 0L && result <> 1L do
            let op = result >>> 32
            let index = int (result &&& 0xFFFFFFFFL)
            let valid = index >= 0 && index < blocks
            let ok =
                if op = 2L && valid then ProfileServices.readBlock store index page
                elif op = 3L && valid then ProfileServices.writeBlock store index page
                elif op = 4L && index = 0 then
                    let flushed = ProfileServices.flush store
                    if flushed then
                        putS "[PKG-APP] flushed "
                        putS package
                        putS "\n"
                    flushed
                else false
            result <- callGuest img heap (pack opStoreResult (if ok then 1L else 0L))
            remaining <- remaining - 1
        if ProfileServices.endBlocks store && (result = 0L || result = 1L) then result
        else -1L

// A granted Render/1 session, and the private memory in which the guest writes its
// envelopes. The guest sees neither the session nor the key of a finished image.
type private Renderer = { Session: RenderGuest.Client; Buffer: int; Scratch: KPtr }

let private closeRenderer (r: Renderer) =
    RenderGuest.close r.Session
    bufRelease r.Buffer

let private openRenderer (tx: SendEndpoint) (rx: RecvEndpoint) : Renderer option =
    let session = RenderGuest.connect (WireIpc.pair<unit> tx rx)
    let buffer = bufAllocPrivate (RenderBytes * 1<bytes>) // zeroed
    let scratch = if buffer <> 0 && bufIsContig buffer = 1 then bufAddrPtr buffer else kptrNull
    if kIsNull scratch || RenderGuest.next session <= 0 then
        RenderGuest.close session
        if buffer <> 0 then bufRelease buffer
        None
    else Some { Session = session; Buffer = buffer; Scratch = scratch }

// Paint control page: +0 frame pointer, +8 stride, +12 width, +16 height. +24..+47
// are zero except with a render session: +24 envelope memory, +32 its size, +36 the
// envelope's length, set by the guest, and +40 the serial to encode. The window then
// shows the finished image, and nothing is presented without one.
//
// An app with text input may lack glyphs that the host has. After its Paint, Glyphs
// is called with the index of the first wanted command at +0 (i32). The app writes up
// to 511 WindowWire brush, clip and textGlyph words from +8 on and replies with their
// number, 0 at the end. They are drawn over the frame, in window coordinates.
let private paintFrame (img: Image) (heap: ManagedWindow) (ctrl: KPtr) (surface: RawSurface.Client)
                       (renderer: Renderer option) (glyphs: bool) (w: int) (h: int) : bool =
    RawSurface.presentWith surface (fun handle len ->
        let fb = bufAddrPtr handle
        if kIsNull fb || len < w * h * 4 then false
        else
            kWr64 ctrl 0<bytes> (int64 fb)
            kWr32 ctrl 8<bytes> (w * 4)
            kWr32 ctrl 12<bytes> w
            kWr32 ctrl 16<bytes> h
            kZero (kAdd ctrl 24<bytes>) 24<bytes>
            match renderer with
            | None ->
                let fetch start =
                    kWr32 ctrl 0<bytes> start
                    callGuest img heap (pack opGlyphs (int64 ctrl))
                callGuest img heap (pack opPaint (int64 ctrl)) = 1L &&
                (not glyphs || NativeWindowHost.paintText fb w h ctrl fetch)
            | Some r ->
                let serial = RenderGuest.next r.Session
                kWr64 ctrl 24<bytes> (int64 r.Scratch)
                kWr32 ctrl 32<bytes> RenderBytes
                kWr32 ctrl 40<bytes> serial
                if serial <= 0 || callGuest img heap (pack opPaint (int64 ctrl)) <> 1L then false
                else
                    // draw also checks this, but does not know the size of Scratch.
                    let length = kRd32 ctrl 36<bytes>
                    let key =
                        if length <= 0 || length > RenderBytes then 0
                        else RenderGuest.draw r.Session w h r.Scratch length
                    if key > 0 then RenderGuest.paint fb w h key
                    key > 0)

// The child's private copy of the typefaces, cleared once offered so that they do
// not occupy its heap for the window's lifetime.
type private FaceOffer =
    { mutable Faces: (byte[] * byte[]) option
      mutable Mono: byte[] option }

// Copied into the child's heap. It holds every ticket and grant itself.
type private Root =
    { Gpu: GpuPort
      Width: int
      Height: int
      Code: Image
      Package: Packages.PackageRef
      Store: ProfileServices.Client
      Offer: FaceOffer
      RenderSend: SendEndpoint // zero without a render grant
      RenderReceive: RecvEndpoint }

// The printable character of a key press or repeat on a US layout, else 0. It
// ignores Ctrl, Alt and Meta: the guest has the modifiers to recognize a chord.
let private printable (scalar: int) (mods: int) : int =
    let kind = scalar >>> 16
    if kind <> 0x0101 && kind <> 0x0102 then 0
    else
        // KeyMap takes X11 keycodes (evdev + 8) and gives other keys longer names.
        match KeyMap.translate ((scalar &&& 0xFFFF) + 8) (mods &&& 0x22 <> 0) with
        | Some s when s.Length = 1 && int s.[0] >= 0x20 && int s.[0] < 0x7F -> int s.[0]
        | _ -> 0

// Input control page: +0 RawSurface scalar, +4 x, +8 y of the current pointer,
// +12 modifiers (keys only), +16 printable Unicode scalar or 0. A guest must copy
// what it needs before it replies. Guests without the op reply 0. With text input the
// scalar is always 0: text then comes only from the input method.
let private writeInput (ctrl: KPtr) (ev: RawSurface.RawInput) (x: int) (y: int) (typed: bool) =
    kWr32 ctrl 0<bytes> ev.Scalar
    kWr32 ctrl 4<bytes> x
    kWr32 ctrl 8<bytes> y
    kWr32 ctrl 12<bytes> ev.Mods
    kWr32 ctrl 16<bytes> (if typed then printable ev.Scalar ev.Mods else 0)

// ---- text input ----------------------------------------------------------------
//
// An app opts in by answering WindowWire.textTarget after its Init with textInactive or
// its caret rectangle; older guests reply 0. The input method then runs here, in the
// same session adapter as a native window's. The app gets focus, textByte, textDone,
// textRange and edit words, and is asked for its caret again after every event. It
// replies idle to each accepted textByte, and to the others idle, or redraw until its
// next Paint. The input method, layout, lease and candidate panel never reach it.
//
// Pointer input, Ctrl, Alt and Meta chords, and the navigation for which WindowWire has
// no edit still arrive through Input. Focus arrives only here.

/// What the app has been sent, which NativeInput keeps to itself.
type private TextState =
    { mutable Marked: bool // preedit bytes since the last snapshot
      mutable Composing: bool
      mutable Refused: bool } // the app itself replied with a fault

/// The binding is the window's input session, which never reaches the app.
type private TextInput =
    { Session: NativeInput.Session
      State: TextState
      Binding: InputSession.Binding }

let private live status = status = WindowWire.idle || status = WindowWire.redraw

/// The status of two steps, the first of which was live.
let private both first second =
    if live second && first = WindowWire.redraw then first else second

let private openText (img: Image) (heap: ManagedWindow) (ctrl: KPtr) (binding: InputSession.Binding) : TextInput option =
    let state = { Marked = false; Composing = false; Refused = false }
    let send word =
        let kind = WindowWire.tag word
        if kind = 27 then
            if WindowWire.code word = 0 then state.Marked <- true
        elif kind = 28 || kind = 7 then // a snapshot, or a focus change, which drops it
            state.Composing <- kind = 28 && state.Marked
            state.Marked <- false
        kWr64 ctrl 0<bytes> word
        let reply = callGuest img heap (pack opText (int64 ctrl))
        if reply = WindowWire.fault then state.Refused <- true
        reply
    let target = send WindowWire.textTarget
    if target = WindowWire.textInactive || WindowWire.tag target = WindowWire.caretTag then
        Some { Session = NativeInput.create send false; State = state; Binding = binding }
    else None

// A failed input method must not take the document with it. Cycling the focus drops a
// half-sent snapshot and the engine; the next key opens a new one.
let private recover (text: TextInput) status =
    if live status || text.State.Refused then status
    else
        putS "[PKG-APP] input method failed\n"
        let left = NativeInput.focus text.Session false
        if live left then both left (NativeInput.focus text.Session true) else left

/// End any composition, then pass the event on as raw input.
let private afterText (text: TextInput) (raw: RawSurface.RawInput -> int64) ev =
    let status = recover text (NativeInput.cancel text.Session)
    if live status then both status (raw ev) else status

let private textKey (text: TextInput) (raw: RawSurface.RawInput -> int64) (ev: RawSurface.RawInput) =
    let code = ev.Scalar &&& 0xFFFF
    let value = (ev.Scalar >>> 16) &&& 3
    let modifier =
        match code with
        | 29 | 42 | 54 | 56 | 97 | 100 | 125 | 126 -> true
        | _ -> false
    let navigation =
        match code with
        | 104 | 109 -> true // Page Up, Page Down
        | 102 | 103 | 105 | 106 | 107 | 108 | 111 -> ev.Mods &&& 0x22 <> 0 // selects or cuts
        | _ -> false
    if value = 0 || modifier then WindowWire.idle
    elif ev.Mods &&& 0xdd <> 0 || (navigation && not text.State.Composing) then afterText text raw ev
    else recover text (NativeInput.key text.Session code value ev.Mods)

let private textEvent (text: TextInput) (raw: RawSurface.RawInput -> int64) (ev: RawSurface.RawInput) : int64 =
    let adopt () =
        let struct (source, lease) = InputSession.current text.Binding
        NativeInput.source text.Session source lease WindowWire.idle
    match ev.Scalar >>> 24 with
    | 0x01 -> textKey text raw ev
    | 0x03 when ev.Scalar &&& 0x10000 <> 0 -> afterText text raw ev
    | 0x05 when ev.Scalar &&& 1 <> 0 ->
        // The session may have begun while the window opened, before anyone polled.
        let status = adopt ()
        if live status then NativeInput.focus text.Session true else status
    | 0x05 -> NativeInput.focus text.Session false
    | _ when ev.Scalar = RawSurface.sessionTag -> adopt ()
    | _ -> raw ev

/// Ask for the caret, and start or end the session to match.
let private refreshText (text: TextInput) w h status =
    if live status then both status (NativeInput.refresh text.Session w h status) else status

// Does nothing while a frame is outstanding. Its release ends pollUntil, so the loop
// comes back here once the caret on screen is the one that the panel will be placed by.
let private syncPanel (text: TextInput) (surface: RawSurface.Client) =
    RawSurface.withLane surface (fun client sid serial ->
        let status = NativeInput.syncPanel text.Session client sid serial NativeWindowHost.paintPanel WindowWire.idle
        if status <> WindowWire.idle && gpuClientAvailable client then
            // The session has forgotten the previous panel, so take it down here.
            putS "[PKG-APP] candidate panel failed\n"
            gpuSetCandidate client sid serial 0L 0L 0 0 0 |> ignore)
    |> ignore

// An app opts in to resizing by answering 1 to Resize with payload 0, before its window
// opens; older guests reply 0. Any other payload is a size, width | height <<< 16. The
// reply 1 accepts it, and 0 leaves the app as it was. Before Init this only checks the
// size. Afterwards the app lays itself out at once, without block requests, and from
// then on it refuses to paint at any other size.
let private acceptsSize (img: Image) (heap: ManagedWindow) (w: int) (h: int) =
    w * h * 4<bytes> <= UmSection.maxSize && // RawSurface bounds both by 4096
    callGuest img heap (pack opResize (int64 w ||| (int64 h <<< 16))) = 1L

// What still reaches an app that refused the size of its window: focus, input sessions
// and button releases, so that no grab or lease outlives a missed event.
let private unsized scalar =
    match scalar >>> 24 with
    | 0x05 -> true
    | 0x03 -> scalar &&& 0x10000 = 0
    | _ -> scalar = RawSurface.sessionTag

// Init control page: +0 width, +4 height, +8 generation, +12 blocks,
// +16 version length (ASCII, 1..32; hosts without a version write 0),
// +20 digest length, +24 digest text, +88 scratch pointer, +96 version text.
// Older guests ignore the version fields. Paint reuses +0..+47. Tick has the
// milliseconds since Init at +0; the reply 1 asks for a repaint.
let private runWindow (root: Root) =
    let gpuPort = root.Gpu
    let img = root.Code
    let pkg = root.Package
    let store = root.Store
    let offer = root.Offer
    let digest = pkg.DigestHex
    let digestPrefix = if digest.Length > 12 then digest.Substring(0, 12) else digest
    let version = pkg.Version // Packages/1 admits only 1..32 printable ASCII
    bufCapStrict ()
    let safeW = max 240 root.Width
    let safeH = max 180 root.Height
    let hasGrant = bufFrozenTake img.Grant
    let ctrl = pageAllocK ()
    if not hasGrant || kIsNull ctrl then
        if hasGrant then bufFrozenRelease img.Grant
        if not (kIsNull ctrl) then pageFreeK ctrl
        gpuClosePort gpuPort
        ProfileServices.closeClient store
        putS "[PKG-APP] FAIL grant/ctrl\n"
    else
        match rtManagedOpenSized semispace img.Base img.Literals img.LiteralSize img.Initializers with
        | None ->
            pageFreeK ctrl
            bufFrozenRelease img.Grant
            gpuClosePort gpuPort
            ProfileServices.closeClient store
            putS "[PKG-APP] FAIL managed heap\n"
        | Some heap ->
            if rtManagedRoot heap 0 = 0L then
                rtManagedClose heap
                pageFreeK ctrl
                bufFrozenRelease img.Grant
                gpuClosePort gpuPort
                ProfileServices.closeClient store
                putS "[PKG-APP] FAIL missing entry root\n"
            else
                // The window opens before the app can opt in to text, so each has a binding.
                let binding = InputSession.create ()
                let granted = int64 root.RenderSend <> 0L
                let resizable = not granted && callGuest img heap (pack opResize 0L) = 1L
                match RawSurface.openAdapterClient gpuPort binding resizable safeW safeH with
                | None ->
                    rtManagedClose heap
                    pageFreeK ctrl
                    bufFrozenRelease img.Grant
                    ProfileServices.closeClient store
                    putS "[PKG-APP] FAIL window open\n"
                | Some surface ->
                    let struct (gen, blocks) = ProfileServices.getInfo store
                    let page = pageAllocK ()
                    if not (kIsNull page) then kZero page (BlockLease.BlockSize * 1<bytes>)
                    // Before Init, which reuses this page. Guests without the op
                    // reply 0 to the first chunk and keep their embedded Noto.
                    let adopted = ShellClient.lendFaces ctrl opFace (callGuest img heap) offer.Faces
                    offer.Faces <- None
                    let monoAdopted = adopted && ShellClient.lendMono ctrl opFace (callGuest img heap) offer.Mono
                    offer.Mono <- None
                    putS (if adopted then "[PKG-APP] faces=ui\n" else "[PKG-APP] faces=embedded\n")
                    putS "[PKG-APP] package="
                    putS pkg.Name
                    putS (if adopted then " ui=yes" else " ui=no")
                    putS (if monoAdopted then " mono=yes\n" else " mono=no\n")
                    // The app's own size. While it refuses that of the window, it keeps
                    // its last one and nothing is painted.
                    let struct (openW, openH) = RawSurface.size surface
                    let mutable fits = not resizable || acceptsSize img heap openW openH
                    let mutable w = if fits then openW else safeW
                    let mutable h = if fits then openH else safeH
                    let dLen = min 64 digestPrefix.Length
                    kWr32 ctrl 0<bytes> w
                    kWr32 ctrl 4<bytes> h
                    kWr32 ctrl 8<bytes> gen
                    kWr32 ctrl 12<bytes> blocks
                    kWr32 ctrl 16<bytes> version.Length
                    kWr32 ctrl 20<bytes> dLen
                    for i = 0 to dLen - 1 do
                        kWr8 ctrl ((24 + i) * 1<bytes>) (int digestPrefix.[i])
                    kWr64 ctrl 88<bytes> (int64 page)
                    for i = 0 to version.Length - 1 do
                        kWr8 ctrl ((96 + i) * 1<bytes>) (int version.[i])
                    let renderer = if granted then openRenderer root.RenderSend root.RenderReceive else None
                    let ready = granted = renderer.IsSome
                    if not ready then putS "[PKG-APP] FAIL render session\n"
                    let send word = dispatch pkg.Name img heap store blocks page word
                    let initOk =
                        ready && blocks > 0 && not (kIsNull page) &&
                        send (pack opInit (int64 ctrl)) = 1L
                    if not initOk then
                        putS "[PKG-APP] FAIL guest init\n"
                    else
                        let text = openText img heap ctrl binding
                        let paint w h = paintFrame img heap ctrl surface renderer text.IsSome w h
                        // A left press is also sent as the older Click. A guest
                        // handles one of the two ops and replies 0 to the other.
                        let raw x y (ev: RawSurface.RawInput) =
                            writeInput ctrl ev x y text.IsNone
                            let input = send (pack opInput (int64 ctrl))
                            if ev.Scalar = BtnLeftDown && (input = 0L || input = 1L) then
                                let payload = (int64 (x &&& 0xFFFF)) ||| (int64 (y &&& 0xFFFF) <<< 16)
                                let click = send (pack opClick payload)
                                if click = 0L then input else click
                            else input
                        // Before the first key, so that the session knows it is a text app.
                        let entered =
                            match text with
                            | Some t -> refreshText t w h WindowWire.idle
                            | None -> WindowWire.idle
                        if text.IsSome then putS "[PKG-APP] text input\n"
                        let began = nowMs ()
                        // A rendered app is painted only on a tick, so that a burst of
                        // input queues no draws. Others are painted after each input.
                        let mutable stale = not (fits && paint w h)
                        putS "[PKG-APP] dynamic .rbo ready sha256="
                        putS digestPrefix
                        putS " gen="
                        putd gen
                        putS " blocks="
                        putd blocks
                        putS "\n"
                        putS "[PKG-VERSION] started version="
                        putS version
                        putS "\n"
                        let mutable px = 0
                        let mutable py = 0
                        let mutable running = live entered
                        let mutable due = if renderer.IsSome then deadlineInUs framePeriod else deadlineNever
                        while running do
                            // Returns waiting input even once the tick is due. A released
                            // frame ends it too, but memory for a missed one comes silently.
                            let wake = if resizable && fits && stale then deadlineInMs 100L<ms> else due
                            let ev = RawSurface.pollUntil surface wake
                            let s = ev.Scalar
                            if s = -1 || s = 0x06000000 then running <- false
                            else
                                if (s >>> 24) = 0x02 then
                                    px <- s &&& 0xFFF
                                    py <- (s >>> 12) &&& 0xFFF
                                let resized = resizable && s = RawSurface.resizeTag
                                if resized then
                                    let struct (newW, newH) = RawSurface.size surface
                                    fits <- acceptsSize img heap newW newH
                                    if fits then
                                        w <- newW
                                        h <- newH
                                        px <- min px (w - 1)
                                        py <- min py (h - 1)
                                let handled =
                                    if s = 0 then 0L // the tick, or a released frame
                                    elif resized then (if fits then 1L else 0L)
                                    elif not fits && not (unsized s) then 0L
                                    else
                                        match text with
                                        | Some t -> textEvent t (raw px py) ev
                                        | None -> if s = RawSurface.sessionTag then 0L else raw px py ev
                                let result =
                                    match text with
                                    | Some t when fits -> refreshText t w h handled
                                    | _ -> handled
                                if result <> 0L && result <> 1L then running <- false
                                elif result = 1L && renderer.IsSome then stale <- true
                                elif fits && (result = 1L || (resizable && stale)) then
                                    stale <- not (paint w h)
                            // The caret of a refused size may lie outside the window.
                            if running && fits then
                                match text with
                                | Some t -> syncPanel t surface
                                | None -> ()
                            if running && deadlinePassed due then
                                kWr32 ctrl 0<bytes> (int (min 0x7FFFFFFFL (int64 (nowMs () - began))))
                                let tick = send (pack opTick (int64 ctrl))
                                if tick <> 0L && tick <> 1L then running <- false
                                elif tick = 1L || stale then stale <- not (paint w h)
                                let next = deadlineNext due framePeriod
                                due <- if remainingUs next < inputShare then deadlineInUs inputShare else next
                        // Retiring the window takes its panel down with it.
                        match text with
                        | Some t -> NativeInput.revoke t.Session
                        | None -> ()
                    Option.iter closeRenderer renderer
                    if not (kIsNull page) then pageFreeK page
                    RawSurface.retire surface
                    ProfileServices.closeClient store
                    rtManagedClose heap
                    pageFreeK ctrl
                    bufFrozenRelease img.Grant

// Does nothing for a ticket that has already closed.
let private closeRender (tx: SendEndpoint) (rx: RecvEndpoint) =
    if int64 tx <> 0L then endpointCloseSend tx |> ignore
    if int64 rx <> 0L then endpointCloseRecv rx |> ignore

let private run (root: Root) =
    runWindow root
    closeRender root.RenderSend root.RenderReceive

/// `uiFaces` is Inter regular and semibold, or None. The bytes are copied into the
/// child with the rest of its root: no grant, handle or view goes with them.
/// `mono` is an optional code face, offered only to a guest that adopted the pair.
/// `render` is the app's end of a render delegation of its own, or None. It is
/// consumed like the window and the store, and the child cannot pass it on.
let start (gpuPort: GpuPort) (w: int) (h: int) (img: Image) (pkgRef: Packages.PackageRef) (store: ProfileServices.Client)
          (uiFaces: (byte[] * byte[]) option) (mono: byte[] option) (render: Wire.Channel<unit> option) : ProcIdentity =
    // Never copy more than a guest accepts: ShellWire.MaxFaceBytes (512 KiB) a face.
    let faces = ShellWire.admitFaces uiFaces
    let code = if faces.IsSome then ShellWire.admitMono mono else None
    let struct (renderTx, renderRx) =
        match render with
        | Some channel -> WireIpc.endpoints channel
        | None -> struct (0L<sendendpoint>, 0L<recvendpoint>)
    let abort child =
        endpointAbort child
        if img.Grant <> noFrozenBuf then bufFrozenReclaim img.Grant child
    let id =
        spawnWithWiring "pkg-app" 0 (heapSize 16777216L<bytes>) 262144L<bytes>
            (fun child ->
                let boundGpu = gpuBindPort gpuPort child
                let movedStore =
                    if ProfileServices.clientAvailable store then ProfileServices.moveClient store child
                    else ProfileServices.emptyClient
                let renderSend = if render.IsNone then renderTx else endpointMoveSend renderTx child false
                let renderReceive = if render.IsNone then renderRx else endpointMoveRecv renderRx child false
                let renderMoved = render.IsNone || (int64 renderSend <> 0L && int64 renderReceive <> 0L)
                if not (gpuPortAvailable boundGpu && ProfileServices.clientAvailable movedStore && renderMoved
                        && bufFrozenShare img.Grant child) then None
                else
                    let root : Root =
                        { Gpu = boundGpu; Width = w; Height = h; Code = img; Package = pkgRef; Store = movedStore
                          Offer = { Faces = faces; Mono = code }
                          RenderSend = renderSend; RenderReceive = renderReceive }
                    Some root)
            run abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        ProfileServices.closeClient store
        closeRender renderTx renderRx
        release img
        putS "[PKG-APP] FAIL spawn\n"
    id
