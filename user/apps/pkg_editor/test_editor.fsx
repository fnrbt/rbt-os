// dotnet fsi --define:RBT --define:ADDR64 user/apps/pkg_editor/test_editor.fsx [screenshot.ppm]
// Drives the guest editor with window events and its real faces and renderer.
#load "../../../os/rc_attrs.fs"
#load "../../../../rbt-renderer/PixelRaster.fs"
#load "../../../../rbt-compiler/stdlib/Collections.fs"
#load "../../../../rbt-compiler/stdlib/Math.fs"
#load "../../../../rbt-compiler/stdlib/Trig.fs"
#load "../../../../rbt-compiler/stdlib/Text.fs"
#load "../../../../rbt-compiler/stdlib/Calendar.fs"
#load "../../../../rbt-renderer/Types.fs"
#load "../../../../rbt-image/src/Types.fs"
#load "../../../../rbt-image/src/Codecs/Core.fs"
#load "../../../../rbt-image/src/Codecs/Resample.fs"
#load "../../../../rbt-renderer/ImageReduction.fs"
#load "../../../../rbt-renderer/Pcf.fs"
#load "../../../../rbt-renderer/Text.fs"
#load "../../../../rbt-renderer/NotoSans.fs"
#load "../../../../rbt-renderer/ShaderMath.fs"
#load "../../../../rbt-renderer/Cmd.fs"
#load "../../../../rbt-renderer/ComponentCompositor.fs"
#load "../../../../rbt-renderer/Backend.fs"
#load "../../../../rbt-renderer/Raster.fs"
#load "../../../../rbt-renderer/Context.fs"
#load "../../browser/WebFont.fs"
#load "../../../lib/graphics/app_canvas.fs"
#load "../../../../rbt-wisp/editor/Rope.fs"
#load "../../../../rbt-wisp/editor/Editing.fs"
#load "../../../../rbt-wisp/editor/KeyMap.fs"
#load "../EditorHistory.fs"
#load "../EditorApp.fs"
#load "../EditorRender.fs"
#load "Editor.fs"

open System.IO

module Workbench = EditorApp.Workbench

let check what ok = if not ok then failwithf "FAIL: %s" what
let ascii (data: byte[]) = System.Text.Encoding.ASCII.GetString data

let registry = WebFont.create ()
let face name =
    let path = Path.Combine(__SOURCE_DIRECTORY__, "../../../assets/fonts", name + ".ttf")
    let handle = WebFont.register registry (File.ReadAllBytes path)
    check (name + " is registered") (handle >= 3)
    match WebFont.scalableFace registry handle with
    | Some font -> font
    | None -> failwithf "FAIL: %s has no usable character map" name
let code = face "JetBrainsMono-Regular"
let body = face "Inter-Regular"
let strong = face "Inter-SemiBold"

let start source width height =
    let session = EditorSession.create code body strong source width height
    EditorSession.paint session |> ignore
    session

// Window events, as RawSurface encodes them. Mods: 1 Ctrl, 2 Shift.
let send session scalar mods x y = EditorSession.dispatch session scalar mods x y
let key session code mods = send session (0x01010000 ||| code) mods 0 0
let tap session code mods = key session code mods |> ignore
let move session x y = send session (0x02000000 ||| (y <<< 12) ||| x) 0 x y |> ignore
let down session x y = send session 0x03010110 0 x y
let up session x y = send session 0x03000110 0 x y |> ignore
let wheel session delta y = send session (0x04000000 ||| (delta &&& 4095)) 0 100 y

let keyA, keyS, keyX, keyZ = 30, 31, 45, 44
let text (session: EditorSession.Session) = ascii (session.Snapshot ())
let message (session: EditorSession.Session) = session.Board.Message

// Pixels as RGB, whichever way round the framebuffer packs them. The toolbar
// background in the top left corner is a known color.
let smoke = 0x0D1520
let pixels session =
    let frame = EditorSession.paint session
    let swap p = ((p &&& 255) <<< 16) ||| (p &&& 0xFF00) ||| ((p >>> 16) &&& 255)
    let raw = Array.init (frame.W * frame.H) (fun i -> int frame.Px.[i] &&& 0xFFFFFF)
    let rgb =
        if raw.[0] = smoke then raw
        elif swap raw.[0] = smoke then Array.map swap raw
        else failwithf "FAIL: toolbar pixel is %06x" raw.[0]
    struct (frame.W, frame.H, rgb)

let screenshot (path: string) session =
    let struct (w, h, rgb) = pixels session
    use file = File.Create path
    let header = System.Text.Encoding.ASCII.GetBytes(sprintf "P6\n%d %d\n255\n" w h)
    file.Write(header, 0, header.Length)
    let data = rgb |> Array.collect (fun p -> [| byte (p >>> 16); byte (p >>> 8); byte p |])
    file.Write(data, 0, data.Length)

// The first frame, at its native size, is the sample in all its colors.
let session = start None 960 620
let struct (w, h, first) = pixels session
check "frame size" (w = 960 && h = 620 && first.Length = w * h)
check "sample source" (text session = EditorSession.sample && message session = "New file")
check "antialiased, highlighted text" ((Array.distinct first).Length > 100)
check "nothing left to paint" (not (EditorSession.needsPaint session))
match fsi.CommandLineArgs with
| [| _; path |] -> screenshot path session
| _ -> ()

// Only Save exists: no output pane, and neither its keys nor buttons.
let board = session.Board
check "a single command" (board.Commands = 1 && not (Workbench.hasOutput board) && board.Split = 620)
for code in [ 63; 64 ] do
    let struct (repaint, bytes) = key session code 0
    check "build and run do nothing" (not repaint && bytes.IsNone && message session = "New file")
for x in 0 .. 959 do
    let inside = x >= board.ButtonX.[0] && x < board.ButtonX.[0] + board.ButtonW.[0]
    check "only Save is a button" (Workbench.press board x 20 = (if inside then 0 else -1))

// Edit, undo and redo by keyboard.
let struct (repaint, noBytes) = key session keyA 0
check "typing repaints and does not save" (repaint && noBytes.IsNone)
check "typing edits" (text session = "a" + EditorSession.sample && message session = "Edited")
tap session keyZ 1
check "undo" (text session = EditorSession.sample)
tap session keyZ 3
check "redo" (text session = "a" + EditorSession.sample)
tap session keyZ 1

// Drag over "module" and type over it.
let metrics = session.Screen.Metrics
let left = 28 + 3 * metrics.Cell
let firstLine = 40 + 32 + metrics.Row / 2
move session left firstLine
down session left firstLine |> ignore
let struct (_, _, beforeDrag) = pixels session
move session (left + 6 * metrics.Cell) firstLine
let struct (_, _, afterDrag) = pixels session
check "selection is drawn" (beforeDrag <> afterDrag)
up session (left + 6 * metrics.Cell) firstLine
move session (left + 9 * metrics.Cell) (firstLine + 2 * metrics.Row)
tap session keyX 0
let edited = "x" + EditorSession.sample.Substring 6
check "typing replaces the dragged selection" (text session = edited)

// Save by keyboard. The status follows the snapshot, not the request.
let save session =
    let struct (repaint, bytes) = key session keyS 1
    check "Ctrl+S repaints" repaint
    match bytes with
    | Some data -> data
    | None -> failwith "FAIL: Ctrl+S gave no snapshot"
let stored = save session
check "snapshot" (ascii stored = edited && message session = "Saving...")
let struct (_, repeated) = send session (0x01020000 ||| keyS) 1 0 0
check "a held Ctrl+S saves once" repeated.IsNone
let struct (_, second) = key session keyS 1
check "one save at a time" second.IsNone
EditorSession.saved session
check "save success" (EditorSession.needsPaint session && message session = "Saved Main.fs" && not board.Failed)
tap session 106 0
check "moving the caret keeps the saved status" (message session = "Saved Main.fs")
tap session keyA 0
check "an edit clears the saved status" (message session = "Edited")
let current = save session
tap session keyA 0
EditorSession.saved session
check "an edit during a save stays unsaved" (message session = "Edited" && text session <> ascii current)

// Save with the button, and reopen in a fresh session.
let struct (_, clicked) = down session (board.ButtonX.[0] + 4) 20
up session (board.ButtonX.[0] + 4) 20
check "the Save button saves" (clicked.IsSome && ascii clicked.Value = text session)
EditorSession.saved session
let reopened = start (Some (ascii clicked.Value)) 960 620
check "reopen" (text reopened = text session && message reopened = "Opened Main.fs")
check "an unedited file saves unchanged" (save reopened = clicked.Value)

// Failure is reported in the toolbar at any useful width, then cleared.
let coral = 0xF3A69C
let hasCoral session =
    let struct (w, _, rgb) = pixels session
    Array.contains coral (Array.sub rgb 0 (w * 39))
for width in [ 960; 320; 160 ] do
    let session = start None width 200
    check "no failure at first" (not (hasCoral session))
    save session |> ignore
    EditorSession.failed session "disk full\nretry later"
    check "save failure" (session.Board.Failed && message session = "Not saved: disk full")
    check (sprintf "failure is visible at width %d" width) (hasCoral session)
    tap session keyA 0
    check "editing after a failure" (message session = "Edited" && not (hasCoral session))
    save session |> ignore
    EditorSession.saved session
    check "retry" (message session = "Saved Main.fs")

// Scroll with the wheel, and page through the document rather than output.
let long = String.concat "" [ for i in 1 .. 200 -> sprintf "let value%d = %d\n" i i ]
let scrolling = start (Some long) 960 620
let struct (_, _, top) = pixels scrolling
let struct (atTop, _) = wheel scrolling 1 300
check "no scroll above the first line" (not atTop)
let struct (scrolled, _) = wheel scrolling -1 300
let struct (_, _, lower) = pixels scrolling
check "wheel scroll" (scrolled && lower <> top)
wheel scrolling 1 300 |> ignore
let struct (_, _, back) = pixels scrolling
check "scroll back" (back = top)
// The last rows belong to the editor, where Development has its output.
let struct (lowScroll, _) = wheel scrolling -1 580
check "the editor has the full height" lowScroll
tap scrolling 109 0
tap scrolling keyA 0
let paged = text scrolling
check "Page Down moves the caret" (paged.Length = long.Length + 1 && paged.[0] = 'l')

// Resize down to nothing useful and back, keeping the text.
for width, height in [ 480, 300; 240, 160; 90, 60; 20, 10; 1, 1; 960, 620 ] do
    EditorSession.resize scrolling width height
    check "resize repaints" (EditorSession.needsPaint scrolling)
    let struct (w, h, _) = pixels scrolling
    check (sprintf "resize to %dx%d" width height) (w = width && h = height)
    let b = scrolling.Board
    if width >= 90 then check "Save fits" (b.ButtonW.[0] > 0 && b.ButtonX.[0] + b.ButtonW.[0] <= width)
check "resize keeps the text" (text scrolling = paged)

// Never offer to overwrite text that could not be shown.
let unreadable = start (Some "let caf\u00E9 = 1\n") 960 620
let struct (_, refused) = key unreadable keyS 1
check "unreadable text is not overwritten" (refused.IsNone && unreadable.Board.Failed)

// The native window shares this dispatch and keeps all of its commands.
let struct (view, _) = EditorApp.workspace metrics "Main.fs" long
let native = Workbench.create metrics "JFS" view
Workbench.resize native 960 620
let nativeKey scalar mods = EditorRender.dispatch native scalar mods 0 0
check "native commands"
    (nativeKey (0x01010000 ||| 63) 0 = 2 && nativeKey (0x01010000 ||| 64) 0 = 1 &&
     nativeKey (0x01010000 ||| keyS) 1 = 0 && nativeKey (0x01020000 ||| 63) 0 = -1)
check "native output pane" (native.Split < 620 && Workbench.press native (native.ButtonX.[2] + 1) 20 = 2)

printfn "PASS: guest editor editing, selection, save, reopen, scroll, resize and failure"
