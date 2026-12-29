#load "../../rbt-compiler/stdlib/Text.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-renderer/RectScene.fs"
#load "../lib/graphics/app_canvas.fs"
#load "../user/apps/PdfScene.fs"
#load "../../rbt-wisp/pdfviewer/PdfNavigation.fs"
#load "../../rbt-wisp/pdfviewer/PdfPages.fs"
#load "../user/apps/PdfApp.fs"
#load "../../rbt-wisp/editor/Rope.fs"
#load "../../rbt-wisp/editor/Editing.fs"
#load "../../rbt-wisp/editor/KeyMap.fs"
#load "../user/apps/EditorHistory.fs"
#load "../user/apps/EditorApp.fs"
#load "../../rbt-image-edit/src/Rbt.ImageEdit.App/ImageEditCore.fs"
#load "../user/boxes/WasmDither.fs"
#load "../user/boxes/WasmMono.fs"
#load "../user/apps/ImageApp.fs"
#load "DocumentChecks.fs"

if DocumentChecks.main () <> 42 then failwith "document checks"
// The build snapshot must include all rope leaves, survive later edits and
// reflect undo. An in-place snapshot would silently compile a different file.
let original = String.replicate 200 "let sample = 1234567890\n"
let struct (workspace, snapshot) = EditorApp.workspace EditorApp.console "Main.fs" original
let before = snapshot ()
workspace.Key 30 0 |> ignore // a at offset zero
let after = snapshot ()
workspace.Key 44 1 |> ignore // Ctrl+Z
let ascii (data: byte[]) = System.Text.Encoding.ASCII.GetString data
if ascii before <> original || ascii after <> "a" + original || ascii (snapshot ()) <> original then
    failwith "workspace build source differs from editor"

// Record what the shared layout draws. Proportional faces are a pixel
// narrower than code here, so mixing up the measures shows.
let metrics: EditorApp.Metrics =
    { Cell = 9; Row = 21; Baseline = 16
      Measure = fun face s -> s.Length * (if face = EditorApp.Code then 9 else 8) }
let inks = ResizeArray<struct (EditorApp.Face * int * int * string)>()
let rounds = ResizeArray<struct (int * int * int * int)>()
let painter w h: EditorApp.Painter =
    let inside what x y width height =
        if x < 0 || y < 0 || x + width > w || y + height > h then failwithf "%s outside a %dx%d window" what w h
    inks.Clear ()
    rounds.Clear ()
    { W = w; H = h
      Box = fun x y width height _ -> inside "fill" x y width height
      Round = fun x y width height _ _ ->
        inside "button" x y width height
        rounds.Add(struct (x, y, width, height))
      Ink = fun face x y _ s -> inks.Add(struct (face, x, y, s)) }

let expectLines columns source expected =
    let lines = EditorApp.Workbench.wrap columns source
    if lines <> expected then failwithf "wrap %d %A: %A" columns source lines
expectLines 5 "abcde\nf" [| "abcde"; "f" |]
expectLines 5 "ab cdefg" [| "ab "; "cdefg" |]
expectLines 5 "abcde fgh\r\n\nx" [| "abcde"; "fgh"; ""; "x" |]
expectLines 8 "a\tb" [| "a   b" |]
expectLines 1 "ab c" [| "a"; "b"; "c" |]

// A tab spans cells up to its stop. Click either side of its middle, then
// type; the character must land where the caret was drawn.
let click x expected =
    let struct (view, source) = EditorApp.workspace metrics "Tab.fs" "\tx = 1"
    view.Draw (painter 480 320)
    let at = inks |> Seq.tryPick (fun (struct (_, left, y, s)) -> if s = "x" then Some (left, y) else None)
    // Three digits of gutter: 28 + 3 * 9 = 55, and then four cells.
    if at <> Some (55 + 4 * 9, 32 + 16) then failwithf "tab ink at %A" at
    view.Pointer x 40 true |> ignore
    view.Pointer x 40 false |> ignore
    view.Key 30 0 |> ignore
    if ascii (source ()) <> expected then failwithf "tab click at %d: %s" x (ascii (source ()))
click (55 + 17) "a\tx = 1"
click (55 + 18) "\tax = 1"
click (55 + 4 * 9 + 5) "\txa = 1"

// Every button is hit exactly where it is drawn, at any width.
for width in [ 90; 160; 260; 420; 800 ] do
    let struct (view, _) = EditorApp.workspace metrics "Main.fs" original
    let board = EditorApp.Workbench.create metrics "Temporary" view
    EditorApp.Workbench.resize board width 540
    EditorApp.Workbench.report board true (String.replicate 40 "error: expected expression\n")
    EditorApp.Workbench.paint board (painter width 540) EditorApp.Workbench.toolbarArea
    if rounds.Count <> 3 then failwithf "%d buttons at width %d" rounds.Count width
    rounds |> Seq.iteri (fun i (struct (x, y, w, h)) ->
        let hit x y = EditorApp.Workbench.press board x y
        if hit x y <> i || hit (x + w - 1) (y + h - 1) <> i || hit (x - 1) y = i || hit (x + w) y = i || hit x (y + h) <> -1 then
            failwithf "button %d at width %d" i width)
    EditorApp.Workbench.paint board (painter width 540) EditorApp.Workbench.all
    // The caret leaves the view on scrolling and returns on the next key.
    let firstRow () =
        view.Draw (painter width 340)
        inks |> Seq.pick (fun (struct (face, x, _, s)) -> if face = EditorApp.Code && x < 55 then Some s else None)
    if width >= 260 then
        view.Draw (painter width 340)
        if not (view.Scroll 9) || firstRow () <> "10" then failwith "editor scroll"
        view.Key 106 0 |> ignore
        if firstRow () <> "1" then failwith "editor caret reveal"
// Resizing below the chrome must neither fail nor draw outside.
for height in [ 1; 30; 41; 70; 120 ] do
    let struct (view, _) = EditorApp.workspace metrics "Main.fs" original
    let board = EditorApp.Workbench.create metrics "Scratch" view
    EditorApp.Workbench.resize board 60 height
    EditorApp.Workbench.report board false "Ready"
    EditorApp.Workbench.paint board (painter 60 height) EditorApp.Workbench.all

let packedPages () =
    use stream = System.IO.File.OpenRead(__SOURCE_DIRECTORY__ + "/../../rbt-wisp/pdfviewer/PdfPages.rbp")
    use reader = new System.IO.BinaryReader(stream)
    PdfPages.pages reader.ReadBytes
if not (DocumentChecks.pdf (packedPages ())) then failwith "packed PDF restoration"
printfn "PASS: editor replace/undo/search, image layer editing, PDF bookmark and scroll restoration"
