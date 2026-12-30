// dotnet fsi scripts/test_paste_view.fsx [proof directory]
// Drives the native clipboard end to end: evdev events through the trusted
// chooser, then PasteView, then a real editor, against the real service. What
// the user sees is read back from pixels by matching the 8x16 console font.
// Prints labels only. Touches the file system only to save the requested proofs.
#load "../../rbt-compiler/stdlib/Text.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-renderer/Types.fs"
#load "../lib/graphics/font.fs"
#load "../lib/graphics/app_canvas.fs"
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../lib/protocols/Paste.fs"
#load "../services/storage/PasteService.fs"
#load "../lib/wayland/wire.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../user/linux/LinuxPaste.fs"
#load "../user/win/apps/WinClipboard.fs"
#load "../user/apps/PastePanel.fs"
#load "../services/input/PasteDesktop.fs"
#load "../../rbt-wisp/editor/Rope.fs"
#load "../../rbt-wisp/editor/Editing.fs"
#load "../../rbt-wisp/editor/KeyMap.fs"
#load "../user/apps/EditorHistory.fs"
#load "../user/apps/EditorApp.fs"
#load "../user/apps/PasteView.fs"

let check what ok = if not ok then failwithf "FAIL: %s" what
let ascii (data: byte[]) = System.Text.Encoding.ASCII.GetString data
let utf8 (text: string) = System.Text.Encoding.UTF8.GetBytes text

let proofDirectory =
    match fsi.CommandLineArgs with
    | [| _ |] -> None
    | [| _; path |] -> Some path
    | _ -> failwith "usage: test_paste_view.fsx [proof directory]"

// ---- Pixels ----

// RGB, or -1 where a tile is transparent.
type Image = { X: int; Y: int; W: int; H: int; Rgb: int[] }

let blank width height =
    Rbt.Renderer.Types.Framebuffer.create width height Rbt.Renderer.Types.Color.white

// Learn the packing of the framebuffer from one known color.
let readProbe () : uint32 =
    let frame = blank 1 1
    (PasteDesktop.canvas frame).Fill 0 0 1 1 0x010203
    frame.Pixels.[0]
let probe = readProbe ()
let swapped =
    match int (probe &&& 0xFFFFFFu) with
    | 0x010203 -> false
    | 0x030201 -> true
    | _ -> failwith "FAIL: canvas color"
let hasAlpha = (probe >>> 24) <> 0u

let snapshot x y (frame: Rbt.Renderer.Types.Framebuffer) : Image =
    let rgb =
        Array.init (frame.W * frame.H) (fun i ->
            let pixel : uint32 = frame.Pixels.[i]
            let p = int (pixel &&& 0xFFFFFFu)
            if hasAlpha && (pixel >>> 24) = 0u then -1
            elif swapped then ((p &&& 255) <<< 16) ||| (p &&& 0xFF00) ||| (p >>> 16)
            else p)
    { X = x; Y = y; W = frame.W; H = frame.H; Rgb = rgb }

let unset = System.Int32.MinValue

// Exactly this glyph: one color for all of its ink, another for all the rest.
let glyph (img: Image) x y (c: char) =
    if x < 0 || y < 0 || x + 8 > img.W || y + 16 > img.H then false
    else
        let first = int c * 16
        let mutable ink = unset
        let mutable paper = unset
        let mutable same = true
        let mutable i = 0
        while same && i < 128 do
            let row = i / 8
            let col = i % 8
            let p = img.Rgb.[(y + row) * img.W + x + col]
            if ((Font.fontGlyphs.[first + row] >>> (7 - col)) &&& 1) = 1 then
                if ink = unset then ink <- p
                elif ink <> p then same <- false
            else
                if paper = unset then paper <- p
                elif paper <> p then same <- false
            if ink <> unset && ink = paper then same <- false
            i <- i + 1
        same

/// The topmost, then leftmost place where this text is drawn on one line.
let find (img: Image) (text: string) =
    let mutable found : struct (int * int) option = None
    let mutable y = 0
    while found.IsNone && y + 16 <= img.H do
        let mutable x = 0
        while found.IsNone && x + 8 * text.Length <= img.W do
            let mutable i = 0
            while i < text.Length && glyph img (x + 8 * i) y text.[i] do i <- i + 1
            if i = text.Length then found <- Some(struct (x, y))
            x <- x + 1
        y <- y + 1
    found

let drawn img text = (find img text).IsSome

let decode img x y =
    if glyph img x y ' ' then Some ' '
    else Seq.tryFind (glyph img x y) (seq { '!' .. '~' })

/// Cells up to the first which is not a character, such as the panel's edge.
let readLine img x y =
    let text = System.Text.StringBuilder()
    let mutable cell = 0
    let mutable reading = true
    while reading do
        match decode img (x + 8 * cell) y with
        | Some c ->
            text.Append c |> ignore
            cell <- cell + 1
        | None -> reading <- false
    text.ToString()

// Wrapping is the panel's business, so blanks at its edges are not compared.
let compact (text: string) = text.Replace(" ", "")

let reads img x y expected =
    let wanted = compact expected
    let mutable got = ""
    let mutable row = 0
    while got.Length < wanted.Length && row < 12 do
        got <- got + compact (readLine img x (y + 18 * row))
        row <- row + 1
    got = wanted

let shows img (expected: string) =
    match find img (expected.Substring(0, min 10 expected.Length)) with
    | Some(struct (x, y)) -> reads img x y expected
    | None -> false

/// The value beside a label of the chooser.
let field img (name: string) expected =
    match find img name with
    | Some(struct (x, y)) -> reads img (x + 64) y expected
    | None -> false

/// The trusted name of a slot, stated here independently of the service.
let targetName slot = "Window " + string (slot + 1)

/// Not even a fragment of the text is drawn.
let conceals img (text: string) =
    Seq.forall (fun i -> not (drawn img (text.Substring(i, 5)))) (seq { 0 .. text.Length - 5 })

// ---- Host ----

type Window =
    { Binding: PasteService.Binding
      Client: Paste.Client
      Host: PasteView.Host
      Slot: int
      View: EditorApp.View ref
      Paint: AppCanvas.Canvas -> unit
      Text: unit -> string }

type Rig =
    { Desk: PasteDesktop.State
      Clock: int64 ref
      Windows: ResizeArray<Window>
      mutable Focused: Window option
      mutable Width: int
      mutable Height: int
      mutable Tile: Image option // the chooser as last drawn
      mutable Redraw: bool }

type Route =
    | Modal // the trusted chooser
    | Clipboard // PasteView
    | Native // the editor, which changed
    | Dropped

let makeRig () : Rig =
    let clock = ref 1000L
    { Desk = PasteDesktop.create (fun () -> clock.Value); Clock = clock
      Windows = ResizeArray<Window>(); Focused = None
      Width = 800; Height = 600; Tile = None; Redraw = false }

// As the editor's own console painter.
let painter (canvas: AppCanvas.Canvas) : EditorApp.Painter =
    { W = canvas.Width
      H = canvas.Height
      Box = canvas.Fill
      Round = (fun x y w h _ color -> canvas.Fill x y w h color)
      Ink = (fun _ x y color s -> canvas.Text x (y - 13) color s) }

let addView (rig: Rig) label slot (view: EditorApp.View ref) paint text : Window =
    let binding = PasteDesktop.connect rig.Desk label
    let client = PasteService.client binding
    let window =
        { Binding = binding; Client = client; Slot = slot; View = view; Paint = paint; Text = text
          Host = PasteView.create client (fun () -> view.Value) }
    rig.Windows.Add window
    window

let addWindow rig label slot source =
    let struct (view, contents) = EditorApp.workspace EditorApp.console "Fixture.txt" source
    let current = ref view
    addView rig label slot current (fun canvas -> current.Value.Draw (painter canvas)) (fun () -> ascii (contents ()))

/// The host runs this after every event.
let update (rig: Rig) =
    for window in rig.Windows do PasteView.tick window.Host |> ignore
    rig.Redraw <- PasteDesktop.refresh rig.Desk
    if not (PasteDesktop.active rig.Desk) then rig.Tile <- None

let focusTo (rig: Rig) (window: Window) =
    match rig.Focused with
    | Some previous -> PasteView.blur previous.Host
    | None -> ()
    PasteDesktop.focus rig.Desk window.Binding window.Slot
    PasteView.focus window.Host
    rig.Focused <- Some window
    update rig

let send (rig: Rig) code value mods =
    let route =
        if PasteDesktop.key rig.Desk code value mods then Modal
        else
            match rig.Focused with
            | None -> Dropped
            | Some window ->
                if PasteView.key window.Host code value mods then Clipboard
                elif value <> 0 && window.View.Value.Key code mods then Native
                else Dropped
    update rig
    route

let point (rig: Rig) x y down =
    let route =
        if PasteDesktop.pointer rig.Desk x y down then Modal
        else
            match rig.Focused with
            | None -> Dropped
            | Some window ->
                if PasteView.pointer window.Host x y down then Clipboard
                elif window.View.Value.Pointer x y down then Native
                else Dropped
    update rig
    route

let keyEscape, keyEnter, keyCtrl, keyShift = 1, 28, 29, 42
let keyA, keyC, keyH, keyV, keyY, keyZ = 30, 46, 35, 47, 21, 44
let keyUp, keyRight, keyDown = 103, 106, 108

/// Press and release. The route is that of the press.
let tap rig code mods =
    let route = send rig code 1 mods
    send rig code 0 mods |> ignore
    route

let chord rig code shift =
    let mods = if shift then 3 else 1
    send rig keyCtrl 1 1 |> ignore
    if shift then send rig keyShift 1 3 |> ignore
    let route = tap rig code mods
    if shift then send rig keyShift 0 1 |> ignore
    send rig keyCtrl 0 0 |> ignore
    route

let active (rig: Rig) = PasteDesktop.active rig.Desk

/// Draw the chooser without showing it.
let render (rig: Rig) =
    match PasteDesktop.image rig.Desk rig.Width rig.Height with
    | None -> failwith "FAIL: an active chooser has an image"
    | Some(struct (x, y, frame)) ->
        let tile = snapshot x y frame
        check "the chooser stays on the screen"
            (x >= 0 && y >= 0 && x + tile.W <= rig.Width && y + tile.H <= rig.Height)
        check "the chooser is centered"
            (abs (2 * x + tile.W - rig.Width) <= 1 && abs (2 * y + tile.H - rig.Height) <= 1)
        rig.Tile <- Some tile

let submit (rig: Rig) = PasteDesktop.submitted rig.Desk
let reply (rig: Rig) ok =
    PasteDesktop.replied rig.Desk ok
    update rig

let present rig =
    render rig
    submit rig
    reply rig true

let tile (rig: Rig) =
    match rig.Tile with
    | Some image -> image
    | None -> failwith "FAIL: the chooser was not drawn"

/// The focused window with the chooser over it, from the pixels last drawn.
let screen (rig: Rig) : Image =
    let frame = blank rig.Width rig.Height
    match rig.Focused with
    | Some window -> window.Paint (PasteDesktop.canvas frame)
    | None -> ()
    let result = snapshot 0 0 frame
    match rig.Tile with
    | None -> ()
    | Some over ->
        for y = 0 to over.H - 1 do
            for x = 0 to over.W - 1 do
                let p = over.Rgb.[y * over.W + x]
                if p >= 0 then result.Rgb.[(over.Y + y) * result.W + over.X + x] <- p
    result

let resizeTo (rig: Rig) width height =
    rig.Width <- width
    rig.Height <- height
    PasteDesktop.resize rig.Desk
    update rig

/// Genuine Ctrl+A, Ctrl+C, or Ctrl+Shift+C for sensitive text.
let copyAll rig window sensitive =
    focusTo rig window
    check "Ctrl+A reaches the editor" (chord rig keyA false = Native)
    check "copy goes to the clipboard" (chord rig keyC sensitive = Clipboard)
    check "copying opens nothing" (not (active rig))

let openChooser rig =
    send rig keyCtrl 1 1 |> ignore
    check "Ctrl+V goes to the clipboard" (send rig keyV 1 1 = Clipboard)
    check "Ctrl+V opens the chooser" (active rig && rig.Redraw)
    send rig keyV 0 1 |> ignore
    send rig keyCtrl 0 0 |> ignore
    check "releasing Ctrl+V keeps the chooser" (active rig)

/// Fresh Enter while the pixels are not known to be on the screen.
let denied rig (window: Window) what =
    let before = window.Text ()
    check (what + ": Enter stays in the chooser") (tap rig keyEnter 0 = Modal)
    check (what + ": Enter is refused") (active rig && window.Text () = before)

let approve rig =
    check "Enter belongs to the chooser" (tap rig keyEnter 0 = Modal)
    check "Enter approves" (not (active rig))

let closed rig (window: Window) before what =
    check (what + ": the chooser closes") (not (active rig))
    check (what + ": no request remains") (not (PasteView.active window.Host))
    check (what + ": the text is unchanged") (window.Text () = before)

/// The place to click on a button of the chooser, in screen coordinates.
let button rig (label: string) =
    let image = tile rig
    match find image label with
    | Some(struct (x, y)) -> struct (image.X + x + 4, image.Y + y + 8)
    | None -> failwithf "FAIL: no button: %s" label

let proofs = ResizeArray<string * byte[]>()
let proof name (img: Image) =
    if proofDirectory.IsSome then
        let header = System.Text.Encoding.ASCII.GetBytes(sprintf "P6\n%d %d\n255\n" img.W img.H)
        let data = Array.zeroCreate<byte> (3 * img.Rgb.Length)
        img.Rgb |> Array.iteri (fun i p ->
            data.[3 * i] <- byte (p >>> 16)
            data.[3 * i + 1] <- byte (p >>> 8)
            data.[3 * i + 2] <- byte p)
        proofs.Add((name, Array.append header data))

let passed label = printfn "ok: %s" label

// ---- Scenarios ----

// Longer than the preview, with characters which the preview escapes.
let payload =
    "alpha\n\tbeta \\ gamma\nThis third line runs well beyond the trusted preview limit.\nomega"
let payloadPreview =
    "\"" + @"alpha\n\tbeta \\ gamma\nThis third line runs well beyond the tru" + "... [truncated] [more lines]\""

let canvasGlyphs () =
    let frame = blank 40 20
    let canvas = PasteDesktop.canvas frame
    check "canvas size" (canvas.Width = 40 && canvas.Height = 20)
    canvas.Fill -5 -5 100 100 0x101010
    canvas.Text 3 2 0xF0F0F0 "Ag~"
    let image = snapshot 0 0 frame
    check "exact glyphs" (find image "Ag~" = Some(struct (3, 2)))
    check "different glyphs do not match" (not (drawn image "Aq~"))
    // Partly outside on every side: clipped, never wrapped or thrown.
    canvas.Fill 0 0 40 20 0x101010
    canvas.Text -4 -3 0xF0F0F0 "A"
    canvas.Text 36 10 0xF0F0F0 "A"
    let image = snapshot 0 0 frame
    let mutable exact = true
    for y = 0 to 19 do
        for x = 0 to 39 do
            let ink left top =
                let col = x - left
                let row = y - top
                col >= 0 && col < 8 && row >= 0 && row < 16
                && ((Font.fontGlyphs.[int 'A' * 16 + row] >>> (7 - col)) &&& 1) = 1
            let expected = if ink -4 -3 || ink 36 10 then 0xF0F0F0 else 0x101010
            if image.Rgb.[y * 40 + x] <> expected then exact <- false
    check "clipped glyphs" exact
    passed "canvas glyphs and clipping"

let ordinary () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 payload
    let dest = addWindow rig "Fixture editor" 2 "head tail"
    copyAll rig source false
    check "copying leaves the source alone" (source.Text () = payload)
    focusTo rig dest
    for _ in 1 .. 4 do check "caret moves" (tap rig keyRight 0 = Native)
    let revision = dest.View.Value.Revision ()
    openChooser rig
    denied rig dest "not drawn"
    render rig
    denied rig dest "drawn only"
    submit rig
    denied rig dest "submitted only"
    reply rig false
    denied rig dest "presentation failed"
    present rig
    check "a presented chooser is idle" (not rig.Redraw)
    let image = tile rig
    for text in [ "Paste from clipboard"; "System prompt"; "Latest item"; "Enter Paste"; "Esc Cancel"; "H History" ] do
        check ("rendered: " + text) (drawn image text)
    check "rendered application" (field image "To app" "Fixture editor")
    check "rendered target" (field image "Target" (targetName dest.Slot))
    check "rendered source" (field image "Source" "Fixture source")
    check "rendered format" (field image "Format" (sprintf "Plain text (UTF-8), %d bytes" payload.Length))
    check "rendered preview" (shows image payloadPreview)
    proof "paste-latest.ppm" (screen rig)
    // Nothing but a plain Enter approves, and keys never reach the editor.
    for mods in [ 0x01; 0x02; 0x04; 0x08; 0x10; 0x20 ] do
        check "modified Enter is swallowed" (tap rig keyEnter mods = Modal && active rig)
    check "typing is swallowed" (tap rig keyA 0 = Modal && active rig)
    check "nothing pasted yet" (dest.Text () = "head tail" && dest.View.Value.Revision () = revision)
    check "fresh Enter" (send rig keyEnter 1 0 = Modal)
    let pasted = "head" + payload + " tail"
    check "exact text, not the preview" (dest.Text () = pasted)
    check "one edit, not typed keys" (dest.View.Value.Revision () = revision + 1)
    check "the request is over" (not (active rig) && not (PasteView.active dest.Host))
    // Enter is still down. The editor must not see the rest of it.
    check "Enter repeat is swallowed" (send rig keyEnter 2 0 = Modal)
    check "Enter release is swallowed" (send rig keyEnter 0 0 = Modal)
    check "no line break leaks" (dest.Text () = pasted)
    let image = screen rig
    check "the pasted text is drawn"
        (drawn image "headalpha" && drawn image "gamma" && drawn image "third line" && drawn image "omega")
    check "the chooser is gone" (not (drawn image "System prompt"))
    proof "paste-pasted.ppm" image
    check "undo" (chord rig keyZ false = Native && dest.Text () = "head tail")
    check "a single undo step" (chord rig keyZ false <> Native && dest.Text () = "head tail")
    check "redo" (chord rig keyY false = Native && dest.Text () = pasted)
    passed "copy, presentation, approval, exact insertion and undo"

let oldAcknowledgements () =
    let rig = makeRig ()
    let first = addWindow rig "Fixture source" 1 "first item"
    let second = addWindow rig "Fixture source" 2 "second item"
    let dest = addWindow rig "Fixture editor" 3 ""
    copyAll rig first false
    copyAll rig second false
    focusTo rig dest
    openChooser rig
    render rig
    submit rig
    check "H before first acknowledgement is swallowed" (tap rig keyH 0 = Modal)
    tap rig keyDown 0 |> ignore
    render rig
    check "unseen prompt does not expose history"
        (drawn (tile rig) "Latest item" && not (drawn (tile rig) "first item"))
    reply rig true
    render rig
    submit rig
    check "H changes the contents" (tap rig keyH 0 = Modal && active rig)
    reply rig true
    denied rig dest "acknowledged before the change"
    // Now the new contents have also been drawn, but not submitted.
    present rig
    tap rig keyH 0 |> ignore
    render rig
    submit rig
    tap rig keyH 0 |> ignore
    render rig
    reply rig true
    denied rig dest "acknowledged an older image"
    // An acknowledgement cannot serve the next request either.
    present rig
    render rig
    submit rig
    check "Escape" (tap rig keyEscape 0 = Modal && not (active rig))
    openChooser rig
    render rig
    reply rig true
    denied rig dest "acknowledged for another request"
    // Nor pixels laid out for another size.
    submit rig
    resizeTo rig 760 560
    reply rig true
    denied rig dest "acknowledged for another size"
    present rig
    approve rig
    check "the presented item is pasted" (dest.Text () = "second item")
    passed "stale acknowledgements"

let privateClipboard () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 "shared"
    let dest = addWindow rig "Fixture editor" 2 "own"
    copyAll rig dest false
    copyAll rig source false
    focusTo rig dest
    tap rig keyRight 0 |> ignore // collapse to the end
    check "Ctrl+Shift+V pastes privately" (chord rig keyV true = Native && not (active rig))
    check "private text" (dest.Text () = "ownown")
    openChooser rig
    present rig
    check "the shared item is offered" (shows (tile rig) "\"shared\"")
    approve rig
    check "shared text" (dest.Text () = "ownownshared")
    check "private again" (chord rig keyV true = Native && dest.Text () = "ownownsharedown")
    passed "private clipboard"

let sensitive () =
    let secret = "SYNTH-CONCEALED-41"
    // No fragment of either may occur in the chooser's own words.
    let older = "vintage ordinary note"
    let rig = makeRig ()
    let plain = addWindow rig "Fixture source" 1 older
    let source = addWindow rig "Fixture vault" 2 secret
    let dest = addWindow rig "Fixture editor" 3 ""
    copyAll rig plain false
    copyAll rig source true
    check "sensitive text is not kept privately" (chord rig keyV true <> Native && source.Text () = secret)
    focusTo rig dest
    openChooser rig
    present rig
    let concealed what =
        let image = tile rig
        check (what + ": concealed") (drawn image "Concealed: marked as sensitive" && drawn image "size hidden")
        check (what + ": source") (field image "Source" "Fixture vault")
        check (what + ": sensitive text is not drawn") (conceals image secret)
        check (what + ": other items are not drawn") (conceals image older)
    concealed "latest"
    let image = screen rig
    check "the whole frame is free of the text" (conceals image secret)
    proof "paste-sensitive.ppm" image
    tap rig keyH 0 |> ignore
    present rig
    check "history position" (drawn (tile rig) "Latest, 1 of 2")
    concealed "history"
    tap rig keyDown 0 |> ignore
    present rig
    check "older item on request" (drawn (tile rig) "Item 2 of 2" && shows (tile rig) ("\"" + older + "\""))
    check "still concealed" (conceals (tile rig) secret)
    tap rig keyUp 0 |> ignore
    present rig
    concealed "back at the latest"
    approve rig
    check "exact sensitive text" (dest.Text () = secret)
    openChooser rig
    present rig
    check "sensitive text pastes once"
        (not (drawn (tile rig) "size hidden") && shows (tile rig) ("\"" + older + "\""))
    tap rig keyEscape 0 |> ignore
    // Expiry, on the exact millisecond. The request stays open, but empty.
    let expireWhileShown () =
        copyAll rig source true
        focusTo rig dest
        rig.Clock.Value <- rig.Clock.Value + 29999L
        openChooser rig
        present rig
        concealed "before expiry"
        rig.Clock.Value <- rig.Clock.Value + 1L
        update rig
        check "expiry keeps the request and redraws" (active rig && rig.Redraw && PasteView.active dest.Host)
        denied rig dest "expired, not redrawn"
        present rig
        let image = tile rig
        check "expiry empties the chooser"
            (drawn image "Nothing to paste" && not (drawn image "Enter Paste") && not (drawn image "size hidden"))
        check "expiry shows no item" (conceals image secret && conceals image older)
        denied rig dest "expired while shown"
    expireWhileShown ()
    check "Escape dismisses the empty chooser" (tap rig keyEscape 0 = Modal)
    closed rig dest secret "dismissed when empty"
    // Left alone, it ends 30 seconds after the request, which was 1 ms before expiry.
    expireWhileShown ()
    rig.Clock.Value <- rig.Clock.Value + 29998L
    update rig
    check "the empty request is still open" (active rig && PasteView.active dest.Host)
    rig.Clock.Value <- rig.Clock.Value + 1L
    update rig
    closed rig dest secret "timed out when empty"
    openChooser rig
    present rig
    check "expired text is not offered" (not (drawn (tile rig) "size hidden"))
    tap rig keyEscape 0 |> ignore
    passed "sensitive text"

// Feed the real portal fields and NT mailbox hint to the same seat that
// presents the native editor's chooser. No platform grants in this fixture.
let importedSensitive () =
    let rig = makeRig ()
    let plain = addWindow rig "Notes" 0 "prior entry"
    let linux = addWindow rig "Component Linux" 1 ""
    let nt = addWindow rig "Windows" 2 ""
    let dest = addWindow rig "Editor" 3 ""
    let first, second = "T4S7-8QR2-AF9", "X5C9-3ZG6-BJ2"
    let concealed source =
        let image = tile rig
        check "trusted origin of imported offer" (field image "Source" source)
        check "imported sensitive metadata visible"
            (drawn image "Concealed: marked as sensitive" && drawn image "size hidden"
             && drawn image "Single use. Not kept in history.")
        check "no imported preview" (conceals image first && conceals image second)
    copyAll rig plain false
    focusTo rig linux
    let set, disconnect = LinuxPaste.openStream linux.Client
    let hex = System.Convert.ToHexString(utf8 first).ToLowerInvariant()
    let ok, _ = set HvVsock.RCT1_PORTAL_CLIPBOARD_SET
                    [| "mime", "text/plain;charset=utf-8"; "sensitive", "1"; "hex", hex |]
    disconnect ()
    check "Linux offer" ok
    focusTo rig dest
    openChooser rig
    present rig
    concealed "Component Linux"
    tap rig keyH 0 |> ignore
    present rig
    concealed "Component Linux"
    let struct (px, py) = button rig "Enter Paste"
    check "armed on the Linux offer" (point rig px py true = Modal)
    focusTo rig nt
    closed rig dest "" "switch during click"
    let mailbox = System.Text.Encoding.Unicode.GetBytes second
    let accepted =
        WinClipboard.dispatch nt.Client (fun () -> mailbox.Length > 0) (fun i -> int mailbox.[i])
            10 mailbox.Length 1 0 0 0 0
    check "Windows offer" (accepted = 1L)
    focusTo rig dest
    openChooser rig
    present rig
    check "old release cannot approve the new offer" (point rig px py false = Modal && active rig)
    concealed "Windows"
    tap rig keyH 0 |> ignore
    present rig
    check "replaced sensitive item is absent" (drawn (tile rig) "Latest, 1 of 2")
    tap rig keyDown 0 |> ignore
    present rig
    check "only ordinary history survived" (shows (tile rig) "\"prior entry\"")
    tap rig keyUp 0 |> ignore
    present rig
    concealed "Windows"
    approve rig
    check "exact imported item once" (dest.Text () = second)
    openChooser rig
    present rig
    check "sensitive import consumed" (shows (tile rig) "\"prior entry\"")
    tap rig keyEscape 0 |> ignore
    passed "Linux and Windows sensitive offers, history and focus change"

let history () =
    let rig = makeRig ()
    let dest = addWindow rig "Fixture editor" 9 ""
    [ "oldest item"; "middle item"; "newest item" ]
    |> List.iteri (fun i text -> copyAll rig (addWindow rig "Fixture source" (i + 1) text) false)
    focusTo rig dest
    openChooser rig
    present rig
    let only text =
        for other in [ "oldest"; "middle"; "newest" ] do
            check ("history shows only the selected item: " + text) (drawn (tile rig) other = (text = other))
    only "newest"
    check "arrows need the history" (tap rig keyDown 0 = Modal)
    present rig
    only "newest"
    check "modified H is ignored" (tap rig keyH 1 = Modal)
    present rig
    check "still the latest" (drawn (tile rig) "Latest item")
    check "H" (send rig keyH 1 0 = Modal && rig.Redraw)
    send rig keyH 2 0 |> ignore
    send rig keyH 0 0 |> ignore
    denied rig dest "history not presented"
    present rig
    check "history opens at the latest" (drawn (tile rig) "Latest, 1 of 3" && drawn (tile rig) "Down Older")
    only "newest"
    // A held arrow repeats. Each step has to be presented again.
    check "Down" (send rig keyDown 1 0 = Modal)
    denied rig dest "older item not presented"
    present rig
    check "second item" (drawn (tile rig) "Item 2 of 3")
    only "middle"
    check "Down repeat" (send rig keyDown 2 0 = Modal)
    send rig keyDown 0 0 |> ignore
    present rig
    check "third item" (drawn (tile rig) "Item 3 of 3")
    only "oldest"
    proof "paste-history.ppm" (screen rig)
    tap rig keyDown 0 |> ignore
    tap rig keyUp 0 |> ignore
    present rig
    only "middle"
    approve rig
    check "the older item is pasted" (dest.Text () = "middle item")
    openChooser rig
    present rig
    check "the next request starts at the latest" (drawn (tile rig) "Latest item")
    only "newest"
    tap rig keyEscape 0 |> ignore
    passed "history"

let hostile () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture\u202Eevil\u001b[2J" 1 ""
    let dest = addWindow rig "Fixture editor" 2 "before"
    focusTo rig source
    for bytes in [ [||]; [| 65uy; 0uy; 66uy |]; [| 0xC3uy; 0x28uy |]; [| 0xEDuy; 0xA0uy; 0x80uy |]; [| 0xC0uy; 0xAFuy |] ] do
        check "malformed text is refused" (not (Paste.offer source.Client false bytes))
    let bytes = utf8 "safe \u202Etxt.exe\u0007\u001b[31m caf\u00e9"
    check "valid UTF-8 is accepted" (Paste.offer source.Client false bytes)
    focusTo rig dest
    let revision = dest.View.Value.Revision ()
    openChooser rig
    present rig
    let image = tile rig
    check "escaped source" (field image "Source" @"Fixture\u202Eevil\x1B[2J")
    check "escaped preview" (shows image ("\"" + @"safe \xE2\x80\xAEtxt.exe\x07\x1B[31m caf\xC3\xA9" + "\""))
    check "true size" (field image "Format" (sprintf "Plain text (UTF-8), %d bytes" bytes.Length))
    approve rig
    // The editor holds ASCII. It takes all of the text or none of it.
    check "nothing is inserted lossily"
        (dest.Text () = "before" && dest.View.Value.Revision () = revision && not (PasteView.active dest.Host))
    check "the editor still works" (tap rig keyA 0 = Native && dest.Text () = "abefore")
    passed "hostile text"

let pointer () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 "item"
    let dest = addWindow rig "Fixture editor" 2 "head tail"
    copyAll rig source false
    focusTo rig dest
    screen rig |> ignore // lays out the editor
    // As the host: a left press and its release, never motion.
    let click x y =
        check "press stays in the chooser" (point rig x y true = Modal)
        check "a press alone does nothing" (active rig)
        check "release stays in the chooser" (point rig x y false = Modal)
    openChooser rig
    render rig
    let struct (px, py) = button rig "Enter Paste"
    click px py
    check "a click before presentation is refused" (active rig && dest.Text () = "head tail")
    present rig
    // Press on Paste, but let go elsewhere; then the reverse.
    let struct (tx, ty) = button rig "Paste from clipboard"
    point rig px py true |> ignore
    point rig tx ty false |> ignore
    check "sliding off Paste cancels the click" (active rig)
    point rig tx ty true |> ignore
    point rig px py false |> ignore
    check "sliding onto Paste is no click" (active rig && dest.Text () = "head tail")
    click px py
    check "a click on Paste approves" (not (active rig) && dest.Text () = "itemhead tail")
    check "undo the click" (chord rig keyZ false = Native && dest.Text () = "head tail")
    // Nothing precedes this click in its request.
    openChooser rig
    present rig
    let struct (fx, fy) = button rig "Enter Paste"
    click fx fy
    check "the first click approves" (not (active rig) && dest.Text () = "itemhead tail")
    check "undo the first click" (chord rig keyZ false = Native && dest.Text () = "head tail")
    openChooser rig
    present rig
    let struct (cx, cy) = button rig "Esc Cancel"
    click cx cy
    closed rig dest "head tail" "Cancel button"
    // Column five of the first line, well above the chooser.
    let x, y = 28 + 3 * 8 + 5 * 8, 40
    openChooser rig
    present rig
    click x y
    closed rig dest "head tail" "click outside"
    check "the click did not move the caret" (tap rig keyA 0 = Native && dest.Text () = "ahead tail")
    check "the same click now reaches the editor" (point rig x y true = Native)
    // The editor is dragging, so there is no settled target.
    check "no request during a drag" (chord rig keyV false = Clipboard && not (active rig))
    point rig x y false |> ignore
    check "caret at the click" (tap rig keyA 0 = Native && dest.Text () = "aheada tail")
    passed "pointer"

let heldKeys () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 "item"
    let dest = addWindow rig "Fixture editor" 2 ""
    copyAll rig source false
    focusTo rig dest
    check "Enter in the editor" (send rig keyEnter 1 0 = Native && dest.Text () = "\n")
    openChooser rig
    present rig
    check "Enter held since before" (send rig keyEnter 2 0 = Modal && active rig)
    check "its release does not approve" (send rig keyEnter 0 0 <> Native && active rig)
    // Pressed too early, and still held when the pixels arrive.
    tap rig keyH 0 |> ignore
    check "early Enter" (send rig keyEnter 1 0 = Modal && active rig)
    present rig
    check "held Enter" (send rig keyEnter 2 0 = Modal && active rig)
    check "released Enter" (send rig keyEnter 0 0 = Modal && active rig)
    check "nothing pasted" (dest.Text () = "\n")
    approve rig
    check "fresh Enter pastes" (dest.Text () = "\nitem")
    // V held throughout asks once and types nothing.
    send rig keyCtrl 1 1 |> ignore
    send rig keyV 1 1 |> ignore
    present rig
    check "V repeat in the chooser" (send rig keyV 2 1 = Modal)
    send rig keyCtrl 0 0 |> ignore
    approve rig
    check "V repeat after the chooser" (send rig keyV 2 0 = Clipboard && not (active rig))
    check "V release" (send rig keyV 0 0 = Clipboard)
    check "pasted once" (dest.Text () = "\nitemitem")
    openChooser rig
    check "Escape needs no presentation" (send rig keyEscape 1 0 = Modal && not (active rig))
    check "Escape repeat" (send rig keyEscape 2 0 = Modal)
    check "Escape release" (send rig keyEscape 0 0 = Modal)
    closed rig dest "\nitemitem" "Escape"
    passed "held keys and Escape"

let focus () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 "item"
    let dest = addWindow rig "Fixture editor" 2 "text"
    let other = addWindow rig "Fixture editor" 3 "other"
    copyAll rig source false
    let identifies (window: Window) (another: Window) =
        focusTo rig window
        openChooser rig
        render rig
        let image = tile rig
        field image "To app" "Fixture editor"
        && field image "Target" (targetName window.Slot)
        && not (field image "Target" (targetName another.Slot))
    check "equal names are told apart by the target" (identifies dest other && identifies other dest)
    // An orderly switch.
    focusTo rig dest
    openChooser rig
    present rig
    focusTo rig other
    closed rig dest "text" "switch"
    focusTo rig dest
    closed rig dest "text" "switch back"
    // Stolen at the seat; the old window has not been told.
    openChooser rig
    present rig
    PasteDesktop.focus rig.Desk other.Binding other.Slot
    update rig
    closed rig dest "text" "steal"
    check "the old window cannot ask" (chord rig keyV false = Clipboard && not (active rig))
    check "nor offer" (not (Paste.offer dest.Client false (utf8 "stolen")))
    // Stolen between approval and delivery.
    focusTo rig dest
    openChooser rig
    present rig
    check "approval before the steal" (PasteDesktop.key rig.Desk keyEnter 1 0)
    PasteDesktop.focus rig.Desk other.Binding other.Slot
    update rig
    send rig keyEnter 0 0 |> ignore
    closed rig dest "text" "steal after approval"
    check "the thief gets nothing" (other.Text () = "other" && not (PasteView.active other.Host))
    // Focus on the same window again is a new generation too.
    focusTo rig dest
    openChooser rig
    present rig
    PasteDesktop.focus rig.Desk dest.Binding dest.Slot
    update rig
    closed rig dest "text" "refocus"
    PasteView.focus dest.Host
    openChooser rig
    PasteDesktop.blur rig.Desk
    update rig
    closed rig dest "text" "blur"
    passed "focus"

let replacement () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 "item"
    let dest = addWindow rig "Fixture editor" 2 "old document"
    copyAll rig source false
    focusTo rig dest
    openChooser rig
    present rig
    let struct (view, contents) = EditorApp.workspace EditorApp.console "Other.txt" "new document"
    dest.View.Value <- view
    PasteView.focus dest.Host
    update rig
    closed rig dest "old document" "replaced document"
    check "the new document is unchanged" (ascii (contents ()) = "new document")
    openChooser rig
    present rig
    approve rig
    check "a new request reaches the new document"
        (ascii (contents ()) = "itemnew document" && dest.Text () = "old document")
    // A replaced application is a new endpoint, whatever its name.
    openChooser rig
    PasteService.disconnect dest.Binding
    update rig
    check "disconnect closes the chooser" (not (active rig) && not (PasteView.active dest.Host))
    let next = addWindow rig "Fixture editor" 2 ""
    focusTo rig next
    check "the old endpoint is dead"
        (not (Paste.offer dest.Client false (utf8 "late")) && (Paste.request dest.Client).IsNone)
    openChooser rig
    present rig
    check "ordinary text survives" (shows (tile rig) "\"item\"")
    approve rig
    check "the new endpoint pastes" (next.Text () = "item")
    // Sensitive text goes with its source.
    copyAll rig source true
    PasteService.disconnect source.Binding
    focusTo rig next
    openChooser rig
    present rig
    check "sensitive text does not survive" (not (drawn (tile rig) "size hidden"))
    tap rig keyEscape 0 |> ignore
    passed "replacement"

let seats () =
    let one = makeRig ()
    let two = makeRig ()
    let source = addWindow one "Fixture source" 1 "item"
    let first = addWindow one "Fixture editor" 2 ""
    let second = addWindow two "Fixture editor" 2 ""
    copyAll one source false
    focusTo one first
    focusTo two second
    openChooser one
    present one
    check "one chooser per seat" (not (active two))
    openChooser two
    present two
    check "the other seat has no text" (drawn (tile two) "Nothing to paste" && not (drawn (tile two) "Enter Paste"))
    denied two second "empty clipboard"
    tap two keyEscape 0 |> ignore
    check "the first chooser is unaffected" (active one)
    PasteDesktop.shutdown two.Desk
    update two
    check "a closed seat does nothing" (chord two keyV false = Clipboard && not (active two))
    check "nor accepts text" (not (Paste.offer second.Client false (utf8 "late")))
    approve one
    check "the first seat pastes" (first.Text () = "item" && second.Text () = "")
    passed "independent seats"

let timeout () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 "item"
    let dest = addWindow rig "Fixture editor" 2 "text"
    copyAll rig source false
    focusTo rig dest
    let advance ms = rig.Clock.Value <- rig.Clock.Value + ms
    openChooser rig
    present rig
    advance 29999L
    update rig
    check "the request is still open" (active rig)
    advance 1L
    update rig
    closed rig dest "text" "request timeout"
    // Approved, but the window does not collect it in time.
    openChooser rig
    present rig
    check "approval" (PasteDesktop.key rig.Desk keyEnter 1 0)
    advance 5000L
    update rig
    send rig keyEnter 0 0 |> ignore
    closed rig dest "text" "approval timeout"
    openChooser rig
    present rig
    approve rig
    check "a new request works" (dest.Text () = "itemtext")
    advance 300000L
    openChooser rig
    present rig
    check "ordinary text expires" (drawn (tile rig) "Nothing to paste")
    tap rig keyEscape 0 |> ignore
    passed "timeouts"

let timeoutInput () =
    let rig = makeRig ()
    let dest = addWindow rig "Editor" 1 "text"
    copyAll rig dest false
    tap rig keyRight 0 |> ignore
    openChooser rig
    present rig
    // No intervening timer wake: the press itself discovers the expiry.
    rig.Clock.Value <- rig.Clock.Value + 30000L
    check "expired chooser absorbs Enter" (send rig keyEnter 1 0 = Modal)
    check "expired Enter repeat" (send rig keyEnter 2 0 = Modal)
    check "expired Enter release" (send rig keyEnter 0 0 = Modal)
    closed rig dest "text" "expired Enter"
    openChooser rig
    present rig
    let struct (x, y) = button rig "Enter Paste"
    rig.Clock.Value <- rig.Clock.Value + 30000L
    check "expired chooser absorbs pointer press" (point rig x y true = Modal)
    check "expired pointer release" (point rig x y false = Modal)
    closed rig dest "text" "expired click"
    PasteDesktop.blur rig.Desk
    PasteView.blur dest.Host
    check "late Ctrl+V cannot paste private text" (chord rig keyV false = Clipboard && dest.Text () = "text")
    focusTo rig dest
    check "focused private paste still works" (chord rig keyV true = Native && dest.Text () = "texttext")
    passed "expiry event ownership and blurred shortcut"

let staleSelection () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 "item"
    let dest = addWindow rig "Fixture editor" 2 "text"
    copyAll rig source false
    focusTo rig dest
    openChooser rig
    present rig
    check "the caret moves behind the chooser" (dest.View.Value.Key keyRight 0)
    approve rig
    closed rig dest "text" "moved caret"
    openChooser rig
    present rig
    check "the text changes behind the chooser" (dest.View.Value.Key keyA 0)
    approve rig
    closed rig dest "taext" "changed text"
    // A settled selection is replaced as a whole.
    chord rig keyA false |> ignore
    openChooser rig
    present rig
    approve rig
    check "the selection is replaced" (dest.Text () = "item")
    check "and restored" (chord rig keyZ false = Native && dest.Text () = "taext")
    passed "stale selection"

let resizing () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 payload
    let dest = addWindow rig "Fixture editor" 2 ""
    copyAll rig source false
    focusTo rig dest
    openChooser rig
    present rig
    resizeTo rig 200 120
    denied rig dest "resized"
    present rig
    check "too small offers only to cancel"
        (drawn (tile rig) "Esc Cancel" && drawn (tile rig) "Too small" && not (drawn (tile rig) "Enter Paste"))
    denied rig dest "too small"
    resizeTo rig 480 400
    denied rig dest "enlarged, not presented"
    present rig
    check "wrapped text is complete"
        (shows (tile rig) payloadPreview && field (tile rig) "To app" "Fixture editor"
         && field (tile rig) "Source" "Fixture source")
    approve rig
    check "pasted after resizing" (dest.Text () = payload)
    openChooser rig
    resizeTo rig 200 120
    present rig
    check "Escape works when too small" (tap rig keyEscape 0 = Modal)
    closed rig dest payload "too small"
    passed "resizing"

// The standalone application shares its document with the clipboard view.
let standalone () =
    let rig = makeRig ()
    let source = addWindow rig "Fixture source" 1 payload
    let struct (app, view) = EditorApp.createWithView ()
    // It has no snapshot, so read it by selecting everything.
    let contents () =
        view.Key keyA 1 |> ignore
        match view.CopySelection () with
        | Some bytes -> ascii bytes
        | None -> ""
    let dest = addView rig "Fixture scratch" 2 (ref view) app.Paint contents
    let original = dest.Text ()
    check "sample document" (original.Length > 0)
    copyAll rig source false
    focusTo rig dest
    chord rig keyA false |> ignore
    openChooser rig
    present rig
    check "application name" (field (tile rig) "To app" "Fixture scratch")
    check "the application draws its sample" (drawn (screen rig) "module")
    approve rig
    let image = screen rig
    check "the application draws the paste" (drawn image "alpha" && drawn image "gamma" && not (drawn image "module"))
    check "exact replacement" (dest.Text () = payload)
    check "undo" (chord rig keyZ false = Native && dest.Text () = original)
    // And as the source.
    copyAll rig dest false
    focusTo rig source
    chord rig keyA false |> ignore
    openChooser rig
    present rig
    approve rig
    check "copied exactly" (source.Text () = original)
    passed "standalone editor"

let scenarios =
    [ "canvasGlyphs", canvasGlyphs
      "ordinary", ordinary
      "oldAcknowledgements", oldAcknowledgements
      "privateClipboard", privateClipboard
      "sensitive", sensitive
      "importedSensitive", importedSensitive
      "history", history
      "hostile", hostile
      "pointer", pointer
      "heldKeys", heldKeys
      "focus", focus
      "replacement", replacement
      "seats", seats
      "timeout", timeout
      "timeoutInput", timeoutInput
      "staleSelection", staleSelection
      "resizing", resizing
      "standalone", standalone ]

// Scenarios are independent, so one failed check does not hide the others.
// Only this script's own labels are caught. Anything else still aborts the run.
let mutable failures = 0
for name, scenario in scenarios do
    try scenario ()
    with Failure label when label.StartsWith("FAIL: ", System.StringComparison.Ordinal) ->
        failures <- failures + 1
        printfn "%s [%s]" label name
if failures > 0 then failwithf "FAIL: %d of %d scenarios" failures scenarios.Length

// Only a run which passed leaves proofs.
match proofDirectory with
| None -> ()
| Some path ->
    System.IO.Directory.CreateDirectory path |> ignore
    for name, bytes in proofs do
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(path, name), bytes)
        printfn "proof: %s" name

printfn "PASS: clipboard chooser and editor paste"
