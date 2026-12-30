// Open With as the user meets it: the real chooser, broker, native receivers and
// memory provider. The test sends keys and clicks, then looks at the final pixels
// and at the files. Pass a directory to also save the main screens as .ppm.
#load "../../../rbt-compiler/stdlib/Text.fs"
#load "../../lib/graphics/app_canvas.fs"
#load "../../lib/graphics/font.fs"
#load "../../../rbt-wisp/editor/Rope.fs"
#load "../../../rbt-wisp/editor/Editing.fs"
#load "../../../rbt-wisp/editor/KeyMap.fs"
#load "../../user/apps/EditorHistory.fs"
#load "../../user/apps/EditorApp.fs"
#load "../../lib/storage/VfsScope.fs"
#load "../../lib/protocols/Powerbox.fs"
#load "../../user/packages/OpenWith.fs"
#load "../../user/apps/PowerboxEditor.fs"
#load "../../user/packages/OpenWithNative.fs"
#load "../../user/apps/OpenWithView.fs"

open System
open System.IO
open System.Text

let mutable checks = 0
let check what passed =
    checks <- checks + 1
    if not passed then failwith what
let unwrap (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "unexpected %A" e

// ---- Screen -----------------------------------------------------------------

type Run = { X: int; Y: int; Ink: int; Text: string }
type Frame = { Width: int; Height: int; Pixels: int[]; Runs: Run[] }

let inked (c: char) row col = (Font.fontGlyphs.[int c * 16 + row] &&& (0x80 >>> col)) <> 0

/// Paint into a fresh, clipped XRGB buffer.
let render width height (paint: AppCanvas.Canvas -> unit) : Frame =
    let pixels = Array.zeroCreate<int> (width * height)
    let runs = ResizeArray<Run>()
    let fill x y w h color =
        for py = max 0 y to min height (y + h) - 1 do
            for px = max 0 x to min width (x + w) - 1 do
                pixels.[py * width + px] <- color
    let text x y ink (s: string) =
        runs.Add { X = x; Y = y; Ink = ink; Text = s }
        for i = 0 to s.Length - 1 do
            for row = 0 to 15 do
                for col = 0 to 7 do
                    if inked s.[i] row col then fill (x + i * 8 + col) (y + row) 1 1 ink
    paint { Width = width; Height = height; Fill = fill; Text = text }
    { Width = width; Height = height; Pixels = pixels; Runs = runs.ToArray() }

let contrast a b =
    let channel shift = abs (((a >>> shift) &&& 255) - ((b >>> shift) &&& 255))
    channel 16 + channel 8 + channel 0

/// Every glyph survived to the final buffer, on a background it stands out from.
let legible (frame: Frame) (run: Run) =
    let mutable ok =
        run.X >= 0 && run.Y >= 0 && run.X + run.Text.Length * 8 <= frame.Width && run.Y + 16 <= frame.Height
    if ok then
        for i = 0 to run.Text.Length - 1 do
            for row = 0 to 15 do
                for col = 0 to 7 do
                    let pixel = frame.Pixels.[(run.Y + row) * frame.Width + run.X + i * 8 + col]
                    let intact =
                        if inked run.Text.[i] row col then pixel = run.Ink else contrast pixel run.Ink >= 150
                    if not intact then ok <- false
    ok

let find (frame: Frame) label = frame.Runs |> Array.tryFind (fun r -> r.Text = label && legible frame r)
let texts (frame: Frame) = frame.Runs |> Array.map (fun r -> r.Text)

let captures = fsi.CommandLineArgs |> Array.tryItem 1
let capture name (frame: Frame) =
    match captures with
    | None -> ()
    | Some directory ->
        Directory.CreateDirectory directory |> ignore
        let header = Encoding.ASCII.GetBytes(sprintf "P6\n%d %d\n255\n" frame.Width frame.Height)
        let body = frame.Pixels |> Array.collect (fun p -> [| byte (p >>> 16); byte (p >>> 8); byte p |])
        File.WriteAllBytes(Path.Combine(directory, name + ".ppm"), Array.append header body)

// ---- Session ----------------------------------------------------------------

let document = "secret-parent/secret-leaf.txt"
let sibling = "secret-parent/sibling.txt"

type Session =
    { View: OpenWithView.State
      Files: VfsScope.Grant
      mutable Frame: Frame }

let sessionOn view =
    let files =
        VfsScope.issueRootGrant (VfsScope.createMemProvider ()) 1L "" VfsScope.ReadWrite (1L <<< 20) 16 |> unwrap
    VfsScope.mkdir files "secret-parent" |> unwrap
    VfsScope.write files document (Encoding.ASCII.GetBytes "marigold") |> unwrap
    VfsScope.write files sibling (Encoding.ASCII.GetBytes "hemlock") |> unwrap
    { View = view; Files = files; Frame = render 1 1 ignore }

/// A session whose desktop and receivers the test can also reach.
let explicitSession () =
    let desktop = OpenWith.create ()
    let client = OpenWith.connect desktop "Source"
    let host = OpenWithNative.create "Work" desktop |> unwrap
    struct (sessionOn (OpenWithView.create desktop client host), desktop, host)

let paintAt width height s =
    s.Frame <- render width height (OpenWithView.paint s.View)
    let drawn = String.Concat(texts s.Frame)
    for hidden in [ "secret"; "sibling"; "hemlock" ] do
        check (sprintf "the screen reveals %s" hidden) (not (drawn.Contains hidden))
let paint s = paintAt 480 320 s
let show s =
    paint s
    OpenWithView.presented s.View

let ask s =
    let shared = VfsScope.openDocument s.Files 1L document VfsScope.ReadWrite |> unwrap |> OpenWith.share
    OpenWithView.start s.View shared "text/plain" |> unwrap

let press, repeat = 1, 2
/// A key event with no new frame.
let blind s code value = OpenWithView.key s.View code value 0 |> ignore
/// Press and release a key. As on the desktop, a frame follows only if asked for.
let chord s mods code =
    if OpenWithView.key s.View code press mods then show s
    if OpenWithView.key s.View code 0 mods then show s
let tap s code = chord s 0 code

let click s label =
    match find s.Frame label with
    | None -> failwithf "no legible %s to click in %A" label (texts s.Frame)
    | Some run ->
        for down in [ false; true; false ] do
            if OpenWithView.pointer s.View (run.X + run.Text.Length * 4) (run.Y + 8) down then show s

let sees s labels =
    for label in labels do
        check (sprintf "%s is not legible in %A" label (texts s.Frame)) (find s.Frame label).IsSome
let lacks s label = check (sprintf "%s is on screen" label) (not (Array.contains label (texts s.Frame)))

let holds s expected =
    let read path = VfsScope.read s.Files path |> unwrap |> Encoding.ASCII.GetString
    check (sprintf "document holds %s, not %s" (read document) expected) (read document = expected)
    check "sibling changed" (read sibling = "hemlock")
let empty host what = check (what + " reached a receiver") (OpenWithNative.app host).IsNone

// Evdev codes.
let escape, enter, letterS, letterD, letterZ = 1, 28, 31, 32, 44
let up, left, right, endKey, down = 103, 105, 106, 107, 108

let readOnly, writable = "Can only read this document", "Can read and change this document"
let typeAndSave s =
    tap s endKey // also moves the caret off the word, which it would overdraw
    tap s letterZ
    chord s 1 letterS

let mutable scenarios = 0
let scenario name body =
    try body ()
    with e -> failwithf "%s: %s" name e.Message
    scenarios <- scenarios + 1

// ---- Behaviour --------------------------------------------------------------

scenario "the default is a viewer that cannot write" (fun () ->
    let struct (s, _, _) = explicitSession ()
    // The second round reopens the chooser after Back.
    for leave in [ (fun () -> tap s escape); (fun () -> click s "Esc Back") ] do
        ask s
        show s
        sees s [ "Source"; "Work"; "Text viewer"; "F# editor"; "View"; readOnly ]
        lacks s "marigold"
        capture "picker" s.Frame
        tap s enter
        sees s [ "Text viewer"; "Work"; "View"; "marigold" ]
        capture "viewer" s.Frame
        typeAndSave s
        sees s [ "marigold" ]
        holds s "marigold"
        leave ()
        check "Back left the receiver open" (not (OpenWithView.active s.View))
        lacks s "marigold"
    OpenWithView.close s.View)

// Keys pressed in the chooser, and what typing z then saves.
for name, keys, access, saved in
    [ "editor by default", [ down ], readOnly, "marigold"
      "Edit taken back", [ down; right; left ], readOnly, "marigold"
      "Edit reset by another app", [ down; right; up; down ], readOnly, "marigold"
      "Edit chosen", [ down; right ], writable, "marigoldz" ] do
    scenario name (fun () ->
        let struct (s, _, _) = explicitSession ()
        ask s
        show s
        for code in keys do tap s code
        sees s [ access ]
        blind s enter press
        show s
        // The approving Enter is still held: it must not type into the editor.
        blind s enter repeat
        blind s enter 0
        sees s [ "F# editor"; "Work"; (if access = writable then "Edit" else "View") ]
        typeAndSave s
        sees s [ saved ]
        holds s saved
        // Saved or read-only, there is nothing to ask about.
        tap s escape
        check "a clean receiver did not close" (not (OpenWithView.active s.View))
        holds s saved
        OpenWithView.close s.View)

scenario "unsaved edits are lost only by an explicit discard" (fun () ->
    let struct (s, _, host) = explicitSession ()
    let question, keep, discard = "Discard unsaved changes and leave?", "Esc Keep editing", "D Discard"
    let retained what =
        check (what + " lost the edits") (OpenWithNative.dirty host)
        holds s "marigold"
    let asks what =
        show s
        sees s [ question; keep; discard ]
        lacks s "marigoldz"
        retained what
    let edits what =
        show s
        sees s [ "F# editor"; "Edit"; "marigoldz" ]
        lacks s question
        retained what
    // The second round also shows that reopening starts from the file.
    for leave in [ (fun () -> tap s letterD); (fun () -> click s discard) ] do
        ask s
        show s
        for code in [ down; right; enter; endKey; letterZ ] do tap s code
        edits "typing"
        OpenWithView.blur s.View
        edits "blur"
        for stay in [ (fun () -> tap s escape); (fun () -> tap s enter); (fun () -> click s keep) ] do
            click s "Esc Back"
            asks "Back"
            stay ()
            edits "Keep editing"

        blind s escape press
        blind s letterD press
        retained "D before any frame"
        paint s
        blind s letterD press
        click s discard
        retained "Discard before the frame was presented"
        OpenWithView.presented s.View
        blind s letterD repeat
        blind s escape repeat
        chord s 1 letterD
        asks "a held or modified key"
        OpenWithView.blur s.View
        leave ()
        retained "Discard before repaint after blur"
        OpenWithView.presented s.View
        leave ()
        retained "Discard on a delayed pre-blur frame"
        asks "blur while asking"
        capture "discard" s.Frame
        leave ()
        check "Discard left the receiver open" (not (OpenWithView.active s.View))
        empty host "after Discard, the document"
        lacks s "marigoldz"
        holds s "marigold"
    OpenWithView.close s.View)

scenario "pointer approval edits exactly one document" (fun () ->
    let s = sessionOn (OpenWithView.native "Source" "Work" |> unwrap)
    ask s
    show s
    click s "F# editor"
    click s "Edit"
    sees s [ writable ]
    click s "View"
    sees s [ readOnly ]
    click s "Edit"
    sees s [ "Source"; "Work"; "F# editor"; "Edit"; writable ]
    capture "edit" s.Frame
    click s "Enter Open"
    sees s [ "F# editor"; "Work"; "Edit" ]
    holds s "marigold"
    typeAndSave s
    sees s [ "marigoldz"; "Saved" ]
    capture "editor" s.Frame
    holds s "marigoldz"
    OpenWithView.close s.View
    check "close left the session active" (not (OpenWithView.active s.View))
    typeAndSave s
    holds s "marigoldz")

scenario "cancelling launches nothing" (fun () ->
    let struct (s, _, host) = explicitSession ()
    for cancel in [ (fun () -> tap s escape); (fun () -> click s "Esc Cancel") ] do
        ask s
        show s
        tap s down
        tap s right
        cancel ()
        check "Cancel left the chooser open" (not (OpenWithView.active s.View))
        tap s enter
        empty host "a cancelled request"
        holds s "marigold"
    OpenWithView.close s.View)

scenario "only a choice on screen can be approved" (fun () ->
    let struct (s, _, host) = explicitSession ()
    ask s
    blind s enter press
    empty host "Enter before any frame"
    paint s
    blind s enter press
    empty host "Enter before the frame was presented"
    OpenWithView.presented s.View
    blind s enter repeat
    empty host "a held Enter"
    blind s down press
    blind s enter press
    empty host "Enter while the screen shows another choice"
    // Too small to name the choice in full.
    OpenWithView.resize s.View
    paintAt 160 100 s
    OpenWithView.presented s.View
    blind s enter press
    empty host "Enter in a clipped window"
    OpenWithView.resize s.View
    show s
    tap s enter
    sees s [ "F# editor"; "Work"; "View" ]
    OpenWithView.close s.View
    empty host "after close, the document")

scenario "a replaced application receives nothing" (fun () ->
    let struct (s, desktop, host) = explicitSession ()
    ask s
    show s
    tap s down
    OpenWithNative.close host
    let replacement = OpenWithNative.create "Work" desktop |> unwrap
    // The same names are still on screen, but they belong to the old one.
    sees s [ "F# editor"; "Work" ]
    tap s enter
    empty host "the stale choice"
    empty replacement "the stale choice"
    sees s [ "The document or application is no longer available." ]
    lacks s "marigold"
    capture "failure" s.Frame
    click s "Esc Close"
    check "the failure stayed open" (not (OpenWithView.active s.View))
    holds s "marigold"
    OpenWithView.close s.View
    OpenWithNative.close replacement)

printfn "PASS: Open With view, %d scenarios, %d checks" scenarios checks
