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
let private paintFrame (img: Image) (heap: ManagedWindow) (ctrl: KPtr) (surface: RawSurface.Client)
                       (renderer: Renderer option) (w: int) (h: int) : bool =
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
            | None -> callGuest img heap (pack opPaint (int64 ctrl)) = 1L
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
// what it needs before it replies. Guests without the op reply 0.
let private writeInput (ctrl: KPtr) (ev: RawSurface.RawInput) (x: int) (y: int) =
    kWr32 ctrl 0<bytes> ev.Scalar
    kWr32 ctrl 4<bytes> x
    kWr32 ctrl 8<bytes> y
    kWr32 ctrl 12<bytes> ev.Mods
    kWr32 ctrl 16<bytes> (printable ev.Scalar ev.Mods)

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
                match RawSurface.openClient gpuPort safeW safeH with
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
                    let dLen = min 64 digestPrefix.Length
                    kWr32 ctrl 0<bytes> safeW
                    kWr32 ctrl 4<bytes> safeH
                    kWr32 ctrl 8<bytes> gen
                    kWr32 ctrl 12<bytes> blocks
                    kWr32 ctrl 16<bytes> version.Length
                    kWr32 ctrl 20<bytes> dLen
                    for i = 0 to dLen - 1 do
                        kWr8 ctrl ((24 + i) * 1<bytes>) (int digestPrefix.[i])
                    kWr64 ctrl 88<bytes> (int64 page)
                    for i = 0 to version.Length - 1 do
                        kWr8 ctrl ((96 + i) * 1<bytes>) (int version.[i])
                    let granted = int64 root.RenderSend <> 0L
                    let renderer = if granted then openRenderer root.RenderSend root.RenderReceive else None
                    let ready = granted = renderer.IsSome
                    if not ready then putS "[PKG-APP] FAIL render session\n"
                    let send word = dispatch pkg.Name img heap store blocks page word
                    let paint () = paintFrame img heap ctrl surface renderer safeW safeH
                    let initOk =
                        ready && blocks > 0 && not (kIsNull page) &&
                        send (pack opInit (int64 ctrl)) = 1L
                    if not initOk then
                        putS "[PKG-APP] FAIL guest init\n"
                    else
                        let began = nowMs ()
                        // A rendered app is painted only on a tick, so that a burst of
                        // input queues no draws. Others are painted after each input.
                        let mutable stale = not (paint ())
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
                        let mutable running = true
                        let mutable due = if renderer.IsSome then deadlineInUs framePeriod else deadlineNever
                        while running do
                            // Returns waiting input even once the tick is due.
                            let ev = RawSurface.pollUntil surface due
                            match ev.Scalar with
                            | 0 -> ()
                            | -1 | 0x06000000 -> running <- false
                            | s ->
                                if (s >>> 24) = 0x02 then
                                    px <- s &&& 0xFFF
                                    py <- (s >>> 12) &&& 0xFFF
                                writeInput ctrl ev px py
                                let input = send (pack opInput (int64 ctrl))
                                // A left press is also sent as the older Click. A guest
                                // handles one of the two ops and replies 0 to the other.
                                let click =
                                    if s = BtnLeftDown && (input = 0L || input = 1L) then
                                        let payload = (int64 (px &&& 0xFFFF)) ||| (int64 (py &&& 0xFFFF) <<< 16)
                                        send (pack opClick payload)
                                    else 0L
                                if (input <> 0L && input <> 1L) || (click <> 0L && click <> 1L) then running <- false
                                elif input = 1L || click = 1L then
                                    if renderer.IsSome then stale <- true else paint () |> ignore
                            if running && deadlinePassed due then
                                kWr32 ctrl 0<bytes> (int (min 0x7FFFFFFFL (int64 (nowMs () - began))))
                                let tick = send (pack opTick (int64 ctrl))
                                if tick <> 0L && tick <> 1L then running <- false
                                elif tick = 1L || stale then stale <- not (paint ())
                                let next = deadlineNext due framePeriod
                                due <- if remainingUs next < inputShare then deadlineInUs inputShare else next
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
