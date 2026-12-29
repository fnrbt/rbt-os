/// Host end of a loaded desktop. Only integers and borrowed raw memory cross
/// the entry; in particular every OS callback runs after the entry returns.
module ShellClient

open ShellWire
module Services = Composit.Shell.Services
module Theme = Composit.Shell.Theme

type WindowInfo = { Id: int; Title: string; AppId: string; Focused: bool }

type Layer =
    { Server: CompositImage.Instance
      Page: KPtr
      Epoch: int64
      ReadStats: unit -> Services.Stats
      mutable Sampled: int64
      Launch: int -> unit
      Focus: int -> unit
      Switch: int -> unit
      Exit: unit -> unit
      Request: unit -> unit
      SelectSource: int -> unit
      // The guest offers a choice of input source. Older ones do not.
      Sources: bool
      // The input source it was last told.
      mutable Source: int
      mutable Invalid: bool }

/// The guest's current theme, or None if the reply is not a well-formed spec.
/// The page is free here: commands run only after the borrowing call returned.
let private readAppearance layer =
    if int (CompositImage.invoke layer.Server (pack ReadAppearance (int64 layer.Page))) <> 1 then None
    else
        let n = kRd32 layer.Page 0<bytes>
        if n <= 0 || n > MaxAppearanceBytes then None
        else Theme.parseAppearance (strFromBytes (kAdd layer.Page 4<bytes>) (n * 1<bytes>))

/// Adopt the user's choice. The compositor hears of it through Theme.onChanged;
/// when it echoes the same spec back, the guest ignores it.
let private adoptAppearance layer =
    match readAppearance layer with
    | None -> failwith "Invalid managed desktop appearance"
    | Some next ->
        if Theme.appearanceSpec next <> Theme.appearanceSpec (Theme.currentAppearance ()) then
            Theme.setAppearance next

let private noteRepaint layer reply =
    if reply &&& Repaint <> 0L then
        layer.Invalid <- true
        layer.Request ()

let private invoke layer word =
    let reply = CompositImage.invoke layer.Server word
    noteRepaint layer reply
    if reply &&& Pending <> 0L then
        let mutable command = CompositImage.invoke layer.Server (pack Poll 0L)
        while command <> 0L do
            match int (command >>> 56) with
            | Launch -> layer.Launch (int command)
            | Focus -> layer.Focus (int command)
            | Switch -> layer.Switch (int command)
            | Exit -> layer.Exit ()
            | AppearanceChanged -> adoptAppearance layer
            | SelectSource ->
                let id = selectedSource word command
                if id >= 0 then layer.SelectSource id
            | _ -> failwith "Invalid managed desktop command"
            command <- CompositImage.invoke layer.Server (pack Poll 0L)
    int reply
let private send layer op = invoke layer (pack op (int64 layer.Page))

// The fixed Home catalog (including monitor rows) and at most eight window
// labels fit in one page. Check the entire record before publishing its size.
let private writeString page offset (value: string) =
    let n = strByteLen value
    let next = nextString offset (int n)
    if next > pageSize then failwith "Desktop label exceeds control page"
    kWr32 page (offset * 1<bytes>) (int n)
    strCopyBytes value (kAdd page ((offset + 4) * 1<bytes>)) n |> ignore
    next

let private writeCatalog page (names: string[]) =
    kWr32 page (CatalogOffset * 1<bytes>) names.Length
    let mutable offset = CatalogOffset + 4
    for name in names do offset <- writeString page offset name

let private writeStats page (stats: Services.Stats) =
    kWr32 page 16<bytes> (int (stats.CpuUsage * 1000000.0))
    kWr64 page 24<bytes> stats.Uptime
    kWr64 page 32<bytes> stats.MemUsed
    kWr64 page 40<bytes> stats.MemTotal

let private sendAppearance layer (appearance: Theme.Appearance) =
    writeString layer.Page 0 (Theme.appearanceSpec appearance) |> ignore
    send layer SetAppearance |> ignore

/// The panel has always been Motif over an unmixed classic desktop, whatever
/// its window style. Say so explicitly, so the guest's settings show the truth.
let private bootAppearance () =
    let current = Theme.currentAppearance ()
    if not (Theme.isShowcase current.Base) &&
       Theme.appearanceSpec current = Theme.appearanceSpec (Theme.preset current.Base) then
        { current with Panel = Theme.motifTheme }
    else current

let private lendChunk (page: KPtr) op (call: int64 -> int64) role (data: byte[]) offset count =
    kWr32 page 0<bytes> role
    kWr32 page 4<bytes> data.Length
    kWr32 page 8<bytes> offset
    kWr32 page 12<bytes> count
    kCopyArrayBytes (kAdd page (FaceHeaderBytes * 1<bytes>)) data offset count
    int (call (pack op (int64 page)))

/// Lend both UI faces to a guest through `page`, which must be free. Nothing is
/// kept or shared: each chunk is copied by the guest before `call` returns. `op`
/// is the guest's own number for ShellWire.Face. True if it adopted them.
let lendFaces (page: KPtr) op (call: int64 -> int64) faces =
    offerFaces faces (fun role data offset count -> lendChunk page op call role data offset count)

/// Lend the optional code face in the same way, once lendFaces returned true and
/// before the guest's Init. A refusal leaves the UI faces adopted.
let lendMono (page: KPtr) op (call: int64 -> int64) (face: byte[] option) : bool =
    offerMono face (fun role data offset count -> lendChunk page op call role data offset count)

/// `uiFaces` is Inter regular and semibold, or None. It is only read here, during
/// startup; a guest that refuses it draws with its embedded Noto.
/// `epoch` is the local Unix ms at boot. A host without a civil clock passes zero or
/// less: elapsed time still runs, but the guest shows no clock or calendar.
/// `source` is the current input source. `selectSource` gets a valid one that the user
/// chose; the guest shows it only once `tick` reports it as current.
let create server width height epoch stats catalog launch focus switch exit request selectSource (source: int)
           (uiFaces: (byte[] * byte[]) option) =
    let page = pageAllocK ()
    if kIsNull page then None
    else
        let now = int64 (nowMs ())
        let offered = int (CompositImage.invoke server (pack SetSource (int64 source))) = 1
        let layer =
            { Server = server; Page = page; Epoch = epoch; ReadStats = stats; Sampled = now
              Launch = launch; Focus = focus; Switch = switch; Exit = exit; Request = request
              SelectSource = selectSource; Sources = offered; Source = source; Invalid = true }
        // First: these borrow the page that Start's fields are about to fill.
        sendAppearance layer (bootAppearance ())
        lendFaces page Face (CompositImage.invoke server) uiFaces |> ignore
        if epoch <= 0L then CompositImage.invoke server (pack NoWallClock 0L) |> ignore
        kWr32 page 0<bytes> width
        kWr32 page 4<bytes> height
        kWr64 page 8<bytes> (epoch + now)
        writeStats page (stats ())
        writeCatalog page catalog
        if send layer Start = 1 then Some layer
        else
            pageFreeK page
            None

let setCatalog layer names =
    writeCatalog layer.Page names
    send layer Catalog |> ignore

let updateWindows layer workspace (windows: WindowInfo list) =
    let page = layer.Page
    let rec write items =
        match items with
        | [] -> 8
        | info :: tail ->
            let offset = write tail
            if offset + 8 > pageSize then failwith "Desktop windows exceed control page"
            kWr32 page (offset * 1<bytes>) info.Id
            kWr32 page ((offset + 4) * 1<bytes>) (if info.Focused then 1 else 0)
            let afterTitle = writeString page (offset + 8) info.Title
            writeString page afterTitle info.AppId
    kWr32 page 0<bytes> workspace
    kWr32 page 4<bytes> (List.length windows)
    write windows |> ignore
    send layer Windows |> ignore

let tick layer (source: int) =
    let now = int64 (nowMs ())
    // Before Tick, whose reply then asks for the repaint.
    if layer.Sources && source <> layer.Source then
        layer.Source <- source
        invoke layer (pack SetSource (int64 source)) |> ignore
    if now - layer.Sampled >= 1000L then
        layer.Sampled <- now
        writeStats layer.Page (layer.ReadStats ())
        send layer Stats |> ignore
    invoke layer (pack Tick (layer.Epoch + now)) = 1

let captures layer x y = invoke layer (CompositWire.request Captures x y) = 1
let reservedTop layer = invoke layer (pack ReservedTop 0L)
let panelMove layer x y = invoke layer (CompositWire.request Move x y) |> ignore
let panelButton layer x y down = invoke layer (CompositWire.request (if down then Press else Release) x y) = 1
let panelScroll layer x y delta = invoke layer (scroll x y delta) = 1
let key layer (code: uint32) down = invoke layer (CompositWire.request Key (int code) (if down then 1 else 0)) = 1
let launcher layer = invoke layer (pack Launcher 0L) |> ignore
let toggleHelp layer = invoke layer (pack Help 0L) |> ignore
let dismiss layer = invoke layer (pack Dismiss 0L) |> ignore
let setReducedMotion layer reduced = invoke layer (pack SetReducedMotion (if reduced then 1L else 0L)) |> ignore
let isAnimating layer = invoke layer (pack IsAnimating 0L) = 1
let toggleAppearance layer = invoke layer (pack ToggleAppearance 0L) |> ignore

/// Publish the host's theme to the panel. Repeating the current one is free.
let setAppearance layer (appearance: Theme.Appearance) = sendAppearance layer appearance

// The parent already owns a contiguous XRGB scratch surface. Lend it for
// this damage box instead of allocating a second overlay on the OS heap.
// Commands wait for the next call: a callback here could change the theme or
// the window list while the caller is still painting this frame.
let blit layer width height (target: KPtr) stride bx0 by0 bx1 by1 =
    let page = layer.Page
    kWrPtr page 0<bytes> target
    kWr32 page 8<bytes> stride
    kWr32 page 12<bytes> width
    kWr32 page 16<bytes> height
    kWr32 page 20<bytes> bx0
    kWr32 page 24<bytes> by0
    kWr32 page 28<bytes> bx1
    kWr32 page 32<bytes> by1
    kWr32 page 36<bytes> (if layer.Invalid then 1 else 0)
    layer.Invalid <- false
    let reply = CompositImage.invoke layer.Server (pack Blit (int64 page))
    noteRepaint layer reply
    if reply &&& Pending <> 0L then layer.Request ()
    if int reply <> 1 then failwith "Invalid desktop framebuffer"

let disposeDesktop layer =
    invoke layer (pack Dispose 0L) |> ignore
    pageFreeK layer.Page
