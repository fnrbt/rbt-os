// The native editor and its trusted choosers, driven as a host drives them:
// keys, pointer, focus, resize and presented frames in; pixels and file bytes out.
// Files live in memory providers. Run from the repository root:
//   dotnet fsi --exec user/apps/test_powerbox_editor.fsx [existing-private-output-directory]
#load "../../../rbt-compiler/stdlib/Text.fs"
#load "../../../rbt-renderer/PixelRaster.fs"
#load "../../../rbt-renderer/Types.fs"
#load "../../../rbt-wisp/editor/Rope.fs"
#load "../../../rbt-wisp/editor/Editing.fs"
#load "../../../rbt-wisp/editor/KeyMap.fs"
#load "../../lib/graphics/font.fs"
#load "../../lib/graphics/app_canvas.fs"
#load "EditorHistory.fs"
#load "EditorApp.fs"
#load "../../lib/storage/VfsScope.fs"
#load "../../lib/storage/BlockClient.fs"
#load "../../lib/storage/SparseRam.fs"
#load "../../lib/storage/Jfs2.fs"
#load "../../lib/protocols/Powerbox.fs"
#load "../../services/storage/PowerboxService.fs"
#load "../../lib/protocols/Paste.fs"
#load "../../services/storage/PasteService.fs"
#load "PastePanel.fs"
#load "../../services/input/PasteDesktop.fs"
#load "../packages/OpenWith.fs"
#load "PowerboxChooser.fs"
#load "PowerboxEditor.fs"
#load "../packages/OpenWithNative.fs"
#load "OpenWithView.fs"
#load "PasteView.fs"
#load "NativeSession.fs"

open System
open System.IO
open System.Text

// ---- Output directory ---------------------------------------------------------

let output =
    match List.ofArray fsi.CommandLineArgs with
    | [] | [ _ ] -> None
    | [ _; path ] ->
        let full = Path.TrimEndingDirectorySeparator (Path.GetFullPath path)
        let checkout = Path.GetFullPath (Path.Combine (__SOURCE_DIRECTORY__, "..", ".."))
        if not (Directory.Exists full) then failwithf "no such directory: %s" full
        if (full + "/").StartsWith (checkout + "/", StringComparison.Ordinal) then
            failwith "the output directory must be outside the checkout"
        Some full
    | _ -> failwith "expected at most one output directory"

// ---- Window -------------------------------------------------------------------

let keyEsc = 1
let keyTab = 15
let keyE = 18
let keyO = 24
let keyEnter = 28
let keyS = 31
let keyDown = 108
let keyA, keyC, keyV, keyX, keyY, keyZ = 30, 46, 47, 45, 21, 44
let ctrl = 1
let ctrlShift = 3

let selectedRow = 0x24506A

type Ink = { X: int; Y: int; Color: int; Words: string }

/// A window's place on a desktop with the trusted clipboard. Windows which share
/// the desktop share its focus, so at most one of them is focused.
type Seat =
    { Desk: PasteDesktop.State
      Binding: PasteService.Binding
      Slot: int }

/// One native window, its last painted frame and the text legible in it. With a
/// seat, the window fills the screen while focused: the clipboard chooser gets all
/// input first, and is drawn over it.
type Window(name: string, session: NativeSession.State, width: int, height: int, ?seat: Seat) =
    let mutable w = width
    let mutable h = height
    let mutable pixels: int[] = [||]
    let mutable inks: Ink[] = [||]
    let mutable front = false
    let mutable tile: struct (int * int * int * int) option = None

    let desk () =
        match seat with
        | Some s when front -> Some s.Desk
        | _ -> None

    // The host does this after every event and callback. Only this opens a chooser.
    let refresh () =
        match seat with
        | Some s -> PasteDesktop.refresh s.Desk |> ignore
        | None -> ()

    let choosing () =
        match desk () with
        | Some d -> PasteDesktop.active d
        | None -> false

    let lit (c: char) row col = (Font.fontGlyphs.[(int c &&& 127) * 16 + row] &&& (0x80 >>> col)) <> 0

    // Text counts only if its glyphs survived everything painted afterwards. A
    // caret may cover two columns of one character, so allow some loss.
    let legible (ink: Ink) =
        let mutable strokes = 0
        let mutable kept = 0
        let mutable gaps = 0
        let mutable filled = 0
        for i = 0 to ink.Words.Length - 1 do
            for row = 0 to 15 do
                for col = 0 to 7 do
                    let x = ink.X + i * 8 + col
                    let y = ink.Y + row
                    let same = x >= 0 && x < w && y >= 0 && y < h && pixels.[y * w + x] = ink.Color
                    if lit ink.Words.[i] row col then
                        strokes <- strokes + 1
                        if same then kept <- kept + 1
                    else
                        gaps <- gaps + 1
                        if same then filled <- filled + 1
        strokes > 0 && kept * 10 >= strokes * 6 && filled * 2 < gaps

    // Exactly this glyph: one color for its ink and another for the rest.
    let glyphAt x y (c: char) =
        let mutable ink = -1
        let mutable paper = -1
        let mutable same = true
        let mutable i = 0
        while same && i < 128 do
            let pixel = pixels.[(y + i / 8) * w + x + i % 8]
            if lit c (i / 8) (i % 8) then
                if ink < 0 then ink <- pixel
                elif ink <> pixel then same <- false
            else
                if paper < 0 then paper <- pixel
                elif paper <> pixel then same <- false
            if ink >= 0 && ink = paper then same <- false
            i <- i + 1
        same

    // The chooser draws its own tile, so its text is read back from the screen.
    let onTile (words: string) : Ink option =
        match tile with
        | None -> None
        | Some (struct (left, top, tileW, tileH)) ->
            let mutable found: Ink option = None
            let mutable y = top
            while found.IsNone && y + 16 <= top + tileH do
                let mutable x = left
                while found.IsNone && x + words.Length * 8 <= left + tileW do
                    let mutable i = 0
                    while i < words.Length && glyphAt (x + i * 8) y words.[i] do i <- i + 1
                    if i = words.Length then found <- Some { X = x; Y = y; Color = 0; Words = words }
                    x <- x + 1
                y <- y + 1
            found

    member _.Width = w
    member _.Height = h
    member _.Pixels = pixels
    member _.Pixel x y = pixels.[y * w + x]
    member _.Inks = inks

    /// Paint a frame which has not reached the screen yet.
    member _.Paint () =
        let frame = Array.create (w * h) -1
        let drawn = ResizeArray<Ink>()
        let fill x y width height color =
            for py = max 0 y to min h (y + height) - 1 do
                for px = max 0 x to min w (x + width) - 1 do
                    frame.[py * w + px] <- color &&& 0xFFFFFF
        let text x y color (words: string) =
            drawn.Add { X = x; Y = y; Color = color &&& 0xFFFFFF; Words = words }
            for i = 0 to words.Length - 1 do
                for row = 0 to 15 do
                    for col = 0 to 7 do
                        if lit words.[i] row col then fill (x + i * 8 + col) (y + row) 1 1 color
        let canvas: AppCanvas.Canvas = { Width = w; Height = h; Fill = fill; Text = text }
        NativeSession.paint session canvas
        if Array.contains -1 frame then failwithf "%s: part of the frame was not painted" name
        tile <- None
        match desk () |> Option.bind (fun d -> PasteDesktop.image d w h) with
        | Some (struct (left, top, chooser)) ->
            for row = 0 to chooser.H - 1 do
                for col = 0 to chooser.W - 1 do
                    let pixel: uint32 = chooser.Pixels.[row * chooser.W + col]
                    frame.[(top + row) * w + left + col] <- int (pixel &&& 0xFFFFFFu)
            tile <- Some (struct (left, top, chooser.W, chooser.H))
        | None -> ()
        pixels <- frame
        inks <- drawn.ToArray () |> Array.filter legible

    member this.Show () =
        this.Paint ()
        desk () |> Option.iter PasteDesktop.submitted
        NativeSession.presented session
        desk () |> Option.iter (fun d -> PasteDesktop.replied d true)
        refresh ()

    /// The host polls between frames. Waiting for a user may poll forever, so there
    /// is no polling while the clipboard chooser holds the answer.
    member _.Pump () =
        for _ in 1 .. 4 do
            if NativeSession.polling session && not (choosing ()) then NativeSession.tick session |> ignore
        refresh ()

    member this.Settle () =
        this.Pump ()
        this.Show ()

    member _.Send code value mods =
        let taken =
            match desk () with
            | Some d -> PasteDesktop.key d code value mods
            | None -> false
        if not taken then NativeSession.key session code value mods |> ignore
        refresh ()

    /// Press and release with no frame in between or after.
    member this.Strike code mods =
        this.Send code 1 mods
        this.Send code 0 mods

    member this.Tap code mods =
        this.Strike code mods
        this.Settle ()

    member _.Point x y down =
        let taken =
            match desk () with
            | Some d -> PasteDesktop.pointer d x y down
            | None -> false
        if not taken then NativeSession.pointer session x y down |> ignore
        refresh ()

    member _.Focus on =
        match seat with
        | Some s when on -> PasteDesktop.focus s.Desk s.Binding s.Slot
        | Some s when front -> PasteDesktop.blur s.Desk
        | _ -> ()
        front <- on
        NativeSession.focus session on |> ignore
        refresh ()

    member _.Resize width height =
        w <- width
        h <- height
        desk () |> Option.iter PasteDesktop.resize
        NativeSession.resize session
        refresh ()

    member _.Close () = NativeSession.close session

    member _.Has words = inks |> Array.exists (fun ink -> ink.Words = words) || (onTile words).IsSome
    member _.Mentions (part: string) =
        inks |> Array.exists (fun ink -> ink.Words.Contains part) || (onTile part).IsSome

    member _.Fail (reason: string) : unit =
        let seen = inks |> Array.map (fun ink -> sprintf "  %4d,%-4d %s" ink.X ink.Y ink.Words)
        failwithf "%s: %s\nlegible text:\n%s" name reason (String.Join ("\n", seen))

    member this.Check reason ok = if not ok then this.Fail reason
    member this.Expect words = this.Check (sprintf "expected %A" words) (this.Has words)
    member this.Refuse words = this.Check (sprintf "unexpected %A" words) (not (this.Has words))

    /// The topmost text with exactly these words.
    member this.Find words =
        this.Expect words
        match onTile words with
        | Some ink -> ink
        | None -> inks |> Array.findBack (fun ink -> ink.Words = words)

    member this.Click words =
        let ink = this.Find words
        this.Point (ink.X + 4) (ink.Y + 8) false
        this.Point (ink.X + 4) (ink.Y + 8) true
        this.Point (ink.X + 4) (ink.Y + 8) false
        this.Settle ()

    member this.Type (words: string) =
        for c in words do
            let row (keys: string) first =
                let i = keys.IndexOf c
                if i < 0 then None else Some (first + i)
            match List.tryPick id [ row "qwertyuiop" 16; row "asdfghjkl" 30; row "zxcvbnm,." 44 ] with
            | Some code -> this.Tap code 0
            | None -> failwithf "no key for %A" c

    // ---- The powerbox chooser

    member _.Asking = inks |> Array.exists (fun ink -> ink.Words = "Requested by F# editor")

    member this.ExpectChooser title =
        this.Check "the chooser is not showing" this.Asking
        this.Expect title

    member this.ExpectNoChooser () = this.Check "the chooser is still showing" (not this.Asking)

    /// Choose a file by its rendered row, then approve with a new Enter.
    member this.Grant file =
        this.Click file
        this.Expect ("/" + file)
        this.Tap keyEnter 0
        this.ExpectNoChooser ()

    /// Name a destination and press Enter once.
    member this.SaveAs file =
        this.Tap keyS ctrlShift
        this.Check "Save as did not ask" this.Asking
        this.Type file
        this.Expect ("/" + file)
        this.Tap keyEnter 0

// ---- Storage ------------------------------------------------------------------

let expectOk what result =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err (e: VfsScope.ScopeError) -> failwithf "%s: %A" what e

/// One provider and a desktop offering only it. Audit is the test's own grant,
/// for concurrent writes and for reading the result after a revocation.
type Source =
    { Desktop: PowerboxService.Desktop
      Grant: VfsScope.Grant
      Audit: VfsScope.Grant }

let write source file (text: string) =
    VfsScope.write source.Audit file (Encoding.ASCII.GetBytes text) |> expectOk ("write " + file)

let checkBytes grant file (expected: string) =
    let actual = VfsScope.read grant file |> expectOk ("read " + file) |> Encoding.ASCII.GetString
    if actual <> expected then failwithf "%s holds %A, expected %A" file actual expected

let expectBytes source file expected = checkBytes source.Audit file expected

let expectFiles source (expected: string list) =
    let actual = VfsScope.list source.Audit "" |> expectOk "list" |> Array.map (fun e -> e.Name) |> Array.sort
    if List.ofArray actual <> List.sort expected then failwithf "files are %A, expected %A" actual expected

let createSource label file text =
    let provider = VfsScope.createMemProvider ()
    let issue holder =
        VfsScope.issueRootGrant provider holder "" VfsScope.ReadWrite 1048576L 32 |> expectOk "root grant"
    let grant = issue 7L
    let source = { Desktop = PowerboxService.create [| (label, grant) |]; Grant = grant; Audit = issue 8L }
    write source file text
    source

let start (window: Window) =
    window.Focus true
    window.Settle ()
    window

let openEditor name source =
    let host = PowerboxService.localHost source.Desktop "F# editor"
    start (Window (name, NativeSession.create (Some host) None, 640, 400))

let finish (window: Window) source =
    window.Close ()
    PowerboxService.shutdown source.Desktop

// ---- Pictures -----------------------------------------------------------------

let checksum (pixels: int[]) =
    let mutable hash = 2166136261u
    for pixel in pixels do
        for shift in [ 16; 8; 0 ] do
            hash <- (hash ^^^ uint32 ((pixel >>> shift) &&& 255)) * 16777619u
    hash

let pictures = ResizeArray<string * uint32>()

let picture name (window: Window) =
    let pixels = window.Pixels
    let colors = (Array.distinct pixels).Length
    let sum = checksum pixels
    if colors < 6 then failwithf "%s: only %d colors" name colors
    for (other, previous) in pictures do
        if previous = sum then failwithf "%s looks exactly like %s" name other
    pictures.Add ((name, sum))
    printfn "%-12s %dx%d, %d colors, %08x" name window.Width window.Height colors sum
    match output with
    | None -> ()
    | Some directory ->
        let header = Encoding.ASCII.GetBytes (sprintf "P6\n%d %d\n255\n" window.Width window.Height)
        let body = pixels |> Array.collect (fun p -> [| byte (p >>> 16); byte (p >>> 8); byte p |])
        File.WriteAllBytes (Path.Combine (directory, name + ".ppm"), Array.append header body)

// ---- Two authorities at once, and what counts as consent ----------------------

let north = createSource "North archive" "memo.txt" "north original"
let south = createSource "South archive" "memo.txt" "south original"
let a = openEditor "north" north
let b = openEditor "south" south

a.Expect "No file"
a.Tap keyE ctrl
b.Tap keyE ctrl
for (window, own, other) in [ (a, "North", "South"); (b, "South", "North") ] do
    window.ExpectChooser "Edit document"
    window.Expect ("Source 1 of 1: " + own + " archive")
    window.Expect "memo.txt"
    window.Check "another desktop's source is visible" (not (window.Mentions other))

let stillAsking reason =
    a.Settle ()
    a.Check (reason + " answered the chooser") a.Asking
    a.Refuse "north original"

// The row was selected, but no frame has shown that.
a.Strike keyDown 0
a.Strike keyEnter 0
stillAsking "Enter before painting"

// Painted, but not yet on screen.
a.Strike keyDown 0
a.Pump ()
a.Paint ()
a.Strike keyEnter 0
stillAsking "Enter before presentation"

a.Strike keyDown 0
a.Pump ()
a.Paint ()
let early = a.Find "Allow editing"
a.Point (early.X + 4) (early.Y + 8) false
a.Point (early.X + 4) (early.Y + 8) true
a.Point (early.X + 4) (early.Y + 8) false
stillAsking "a click before presentation"

a.Tap keyDown 0
a.Send keyEnter 2 0
a.Send keyEnter 0 0
stillAsking "a repeated Enter"

// A new size invalidates the frame the user saw.
a.Tap keyDown 0
a.Resize 720 440
a.Strike keyEnter 0
stillAsking "Enter after a resize"

a.Tap keyDown 0
a.Expect "/memo.txt"
let row = a.Find "memo.txt"
a.Check "the selected row is not highlighted" (a.Pixel (row.X - 4) row.Y = selectedRow)
picture "chooser" a

let waiting = checksum b.Pixels
a.Tap keyEnter 0
a.ExpectNoChooser ()
a.Expect "north original"
a.Expect "Editing"
b.Settle ()
b.ExpectChooser "Edit document"
b.Check "approval in one window changed another" (checksum b.Pixels = waiting)

// Losing focus withdraws the request, and returning does not revive it.
b.Focus false
b.Settle ()
b.ExpectNoChooser ()
b.Focus true
b.Settle ()
b.ExpectNoChooser ()
b.Expect "No file"
b.Refuse "south original"

// The very first press works, with no motion or release before it.
b.Tap keyE ctrl
let first = b.Find "memo.txt"
b.Check "a row began selected" (b.Pixel (first.X - 4) first.Y <> selectedRow)
b.Point (first.X + 4) (first.Y + 8) true
b.Settle ()
b.Check "the first click did not select" (b.Pixel (first.X - 4) first.Y = selectedRow)
b.Point (first.X + 4) (first.Y + 8) false
b.Click "Allow editing"
b.ExpectNoChooser ()
b.Expect "south original"
b.Refuse "north original"

// ---- Edit, cancel, save and Open With -----------------------------------------

a.Type "a"
a.Expect "anorth original"
a.Expect "Editing*"
expectBytes north "memo.txt" "north original"

a.Tap keyE ctrl
a.ExpectChooser "Edit document"
a.Tap keyEsc 0
a.ExpectNoChooser ()
a.Expect "anorth original"
a.Expect "Editing*"

a.Tap keyO ctrlShift
a.Refuse "Text viewer"
a.Expect "anorth original"
a.Expect "Editing*"
expectBytes north "memo.txt" "north original"

a.Tap keyS ctrl
a.Expect "Saved"
a.Expect "Editing"
expectBytes north "memo.txt" "anorth original"
picture "saved" a

a.Tap keyO ctrlShift
a.Expect "Open with"
a.Expect "Text viewer"
picture "open-with" a
a.Tap keyEsc 0
a.Refuse "Text viewer"
a.Expect "anorth original"

a.Tap keyO ctrlShift
a.Click "Text viewer"
a.Tap keyEnter 0
a.Expect "Esc Back"
a.Expect "Text viewer"
a.Check "the viewer does not show the document" (a.Mentions "north original")
a.Tap keyEsc 0
a.Refuse "Esc Back"
a.Expect "anorth original"
a.Expect "Editing"
expectBytes north "memo.txt" "anorth original"

// ---- Conflict, Save as and recovery -------------------------------------------

// Same length, so only the revision tells the two apart.
let concurrent = "anorth ORIGINAL"
a.Type "b"
write north "memo.txt" concurrent
for _ in 1 .. 2 do
    a.Tap keyS ctrl
    a.Check "the conflict is not reported" (a.Mentions "Not saved:")
    a.Expect "Blocked*"
    a.Expect "abnorth original"
    expectBytes north "memo.txt" concurrent
picture "conflict" a

a.SaveAs "copy.txt"
a.ExpectNoChooser ()
a.Expect "abnorth original"
a.Expect "No file"
expectBytes north "copy.txt" "abnorth original"
expectBytes north "memo.txt" concurrent

a.Tap keyE ctrl
a.Grant "copy.txt"
a.Expect "abnorth original"
a.Type "c"
a.Tap keyS ctrl
a.Expect "Saved"
expectBytes north "copy.txt" "cabnorth original"
expectBytes north "memo.txt" concurrent

expectFiles north [ "copy.txt"; "memo.txt" ]
expectFiles south [ "memo.txt" ]
expectBytes south "memo.txt" "south original"
finish a north
finish b south

// ---- Open stays read-only even on a writable grant ----------------------------

let west = createSource "West archive" "notes.txt" "west original"
let reader = openEditor "read-only" west
reader.Tap keyO ctrl
reader.ExpectChooser "Open document"
reader.Grant "notes.txt"
reader.Expect "west original"
reader.Expect "Read-only"
reader.Type "a"
reader.Expect "awest original"
reader.Expect "Read-only*"
reader.Tap keyS ctrl
reader.Expect "awest original"
reader.Expect "Read-only*"
reader.ExpectNoChooser ()
expectBytes west "notes.txt" "west original"
picture "read-only" reader
reader.SaveAs "copy.txt"
reader.ExpectNoChooser ()
expectBytes west "copy.txt" "awest original"
expectBytes west "notes.txt" "west original"
finish reader west

// ---- Replacing a file replaces only what the warning described ----------------

let vault = createSource "Vault" "target.txt" "old version"
let writer = openEditor "replace" vault
writer.Type "ab"
writer.SaveAs "target.txt"
writer.Expect "Replace the existing file?"
expectBytes vault "target.txt" "old version"
picture "replace" writer

// The Enter which opened the warning may still be held.
writer.Send keyEnter 2 0
writer.Settle ()
writer.Expect "Replace the existing file?"
expectBytes vault "target.txt" "old version"

write vault "target.txt" "new version"
writer.Tap keyTab 0
writer.Tap keyEnter 0
writer.ExpectNoChooser ()
writer.Check "the stale replacement is not reported" (writer.Mentions "Not saved:")
writer.Expect "ab"
writer.Expect "No file*"
expectBytes vault "target.txt" "new version"

// Asking again describes the new file, so the same approval now succeeds.
writer.SaveAs "target.txt"
writer.Expect "Replace the existing file?"
writer.Click "Replace file"
writer.ExpectNoChooser ()
writer.Expect "ab"
expectBytes vault "target.txt" "ab"
expectFiles vault [ "target.txt" ]
finish writer vault

// ---- Revocation ---------------------------------------------------------------

let east = createSource "East archive" "memo.txt" "east original"
let revoked = openEditor "revoked" east
revoked.Tap keyE ctrl
revoked.Grant "memo.txt"
revoked.Type "a"
VfsScope.revoke east.Grant
revoked.Tap keyS ctrl
revoked.Check "the revocation is not reported" (revoked.Mentions "Not saved:")
revoked.Expect "aeast original"
expectBytes east "memo.txt" "east original"
expectFiles east [ "memo.txt" ]
finish revoked east

// ---- Without a powerbox -------------------------------------------------------

let plain = start (Window ("default", NativeSession.create None None, 640, 400))
let untouched = checksum plain.Pixels
plain.Type "a"
plain.Check "typing changed nothing" (checksum plain.Pixels <> untouched)
for (code, mods) in [ (keyO, ctrl); (keyE, ctrl); (keyS, ctrl); (keyS, ctrlShift); (keyO, ctrlShift) ] do
    plain.Tap code mods
    plain.ExpectNoChooser ()
    plain.Refuse "Text viewer"
plain.Close ()

// ---- With the clipboard ---------------------------------------------------------

let harbor = createSource "Harbor archive" "memo.txt" "base text"
write harbor "other.txt" "other words"

// Without a clipboard of its own, a delegated editor offers no Paste.
let bare = openEditor "no clipboard" harbor
bare.Expect "Open with"
bare.Refuse "Paste"
bare.Tap keyV ctrl
bare.Refuse "Paste from clipboard"
bare.Expect "No file"
bare.Close ()

let desktop = PasteDesktop.create (fun () -> 1000L)

let openSeated name label slot host width =
    let seat = { Desk = desktop; Binding = PasteDesktop.connect desktop label; Slot = slot }
    let session = NativeSession.create host (Some (PasteService.client seat.Binding))
    start (Window (name, session, width, 400, seat = seat))

let transfer (source: Window) (target: Window) =
    source.Focus false
    target.Focus true
    source.Settle ()
    target.Settle ()

// The clipboard is filled by a real copy in another window of the same desktop.
let donor = openSeated "donor" "Scratch pad" 0 None 640
donor.Tap keyA ctrl
donor.Type "borrowed"
donor.Tap keyA ctrl
donor.Tap keyC ctrl
donor.Expect "borrowed"
let donated = checksum donor.Pixels
donor.Focus false

let editor =
    openSeated "paste" "F# editor" 1 (Some (PowerboxService.localHost harbor.Desktop "F# editor")) 480

let expectPrompt item =
    for words in [ "Paste from clipboard"; "System prompt"; "Window 2"; "\"" + item + "\""; "Enter Paste"; "Esc Cancel" ] do
        editor.Expect words

let expectText text mode =
    editor.Refuse "Paste from clipboard"
    editor.Expect text
    editor.Expect mode

let expectDonorUntouched () =
    donor.Refuse "Paste from clipboard"
    donor.Check "another window received the paste" (checksum donor.Pixels = donated)

// The file chooser does not paste.
editor.Tap keyE ctrl
editor.Tap keyV ctrl
editor.ExpectChooser "Edit document"
editor.Refuse "Paste from clipboard"
editor.Grant "memo.txt"
editor.Type "a"
editor.Tap keyS ctrl
expectText "abase text" "Editing"
editor.Expect "Saved"
expectBytes harbor "memo.txt" "abase text"

// Narrow, every command still fits. Clicking Paste only asks.
for words in [ "Open"; "Edit"; "Save"; "Save as"; "Open with"; "Paste"; "^V" ] do
    let ink = editor.Find words
    editor.Check (words + " is cut off") (ink.X + words.Length * 8 <= editor.Width)
editor.Click "Paste"
expectPrompt "borrowed"
editor.Expect "Saved"
editor.Expect "Editing"
expectBytes harbor "memo.txt" "abase text"
picture "paste-prompt" editor
editor.Tap keyEsc 0
expectText "abase text" "Editing"
editor.Expect "Saved"
expectBytes harbor "memo.txt" "abase text"

// Enter counts only once the chooser has been on screen.
editor.Resize 640 400
editor.Settle ()
editor.Strike keyV ctrl
editor.Strike keyEnter 0
editor.Settle ()
expectPrompt "borrowed"
editor.Click "Enter Paste"
let pasted = "aborrowedbase text"
expectText pasted "Editing*"
editor.Refuse "Saved"
picture "pasted" editor
editor.Tap keyZ ctrl
expectText "abase text" "Editing*"
editor.Tap keyY ctrl
expectText pasted "Editing*"
expectBytes harbor "memo.txt" "abase text"
editor.Tap keyS ctrl
expectText pasted "Editing"
editor.Expect "Saved"
expectBytes harbor "memo.txt" pasted

// Losing focus cancels a request, even one approved but not yet delivered.
for approved in [ false; true ] do
    editor.Tap keyV ctrl
    expectPrompt "borrowed"
    if approved then
        editor.Send keyEnter 1 0
        editor.Paint ()
        editor.Refuse "Paste from clipboard"
    transfer editor donor
    if approved then
        donor.Send keyEnter 0 0
        donor.Settle ()
    expectDonorUntouched ()
    transfer donor editor
    expectText pasted "Editing"
    expectBytes harbor "memo.txt" pasted

// While the editor asks about unsaved text, the clipboard cannot reach it.
let question = "Opening another file discards your edits"
let edited = "aborrowedzbase text"
editor.Type "z"
editor.Tap keyA ctrl
editor.Tap keyE ctrl
editor.Grant "other.txt"
editor.Expect question
for code in [ keyC; keyX; keyV ] do
    editor.Tap code ctrl
    expectText edited "Editing*"
    editor.Expect question
picture "discard" editor
editor.Click "Keep editing"
editor.Refuse question
expectText edited "Editing*"

// The old text and its selection are the target again, and nothing was copied.
editor.Tap keyV ctrl
expectPrompt "borrowed"
editor.Tap keyEnter 0
expectText "borrowed" "Editing*"
editor.Tap keyZ ctrl
expectText edited "Editing*"

// Edits are not given up for a file which changed after it was chosen.
editor.Tap keyE ctrl
editor.Grant "other.txt"
editor.Expect question
write harbor "other.txt" "OTHER words"
editor.Tap keyEnter ctrl
editor.Refuse question
editor.Check "the changed file is not reported" (editor.Mentions "Not opened:")
expectText edited "Editing*"
expectBytes harbor "memo.txt" pasted

// Cutting is an edit like any other. Ctrl+Shift+V pastes privately, unasked.
editor.Tap keyS ctrl
editor.Tap keyA ctrl
expectText edited "Editing"
editor.Expect "Saved"
editor.Tap keyX ctrl
editor.Refuse edited
editor.Refuse "Saved"
editor.Expect "Editing*"
expectBytes harbor "memo.txt" edited
editor.Tap keyV ctrlShift
expectText edited "Editing*"
editor.Tap keyS ctrl
editor.Expect "Saved"
expectBytes harbor "memo.txt" edited

// Neither the application chooser nor the receiver can be pasted into.
editor.Tap keyO ctrlShift
editor.Expect "Text viewer"
editor.Tap keyV ctrl
editor.Refuse "Paste from clipboard"
editor.Click "Text viewer"
editor.Tap keyEnter 0
editor.Expect "Esc Back"
editor.Expect edited
editor.Refuse "Paste"
let received = checksum editor.Pixels
editor.Tap keyV ctrl
editor.Check "the receiver was changed" (checksum editor.Pixels = received)
picture "paste-viewer" editor
editor.Tap keyEsc 0
editor.Refuse "Esc Back"
expectText edited "Editing"
expectBytes harbor "memo.txt" edited

// The shared clipboard now holds the cut text. A same-size write elsewhere
// blocks saving the result, which Save as recovers.
let doubled = edited + edited
let elsewhere = edited.ToUpperInvariant ()
editor.Tap keyV ctrl
expectPrompt edited
editor.Tap keyEnter 0
expectText doubled "Editing*"
write harbor "memo.txt" elsewhere
editor.Tap keyS ctrl
editor.Check "the conflict is not reported" (editor.Mentions "Not saved:")
expectText doubled "Blocked*"
expectBytes harbor "memo.txt" elsewhere
editor.SaveAs "copy.txt"
expectText doubled "No file"
expectBytes harbor "copy.txt" doubled
expectBytes harbor "memo.txt" elsewhere

// Revoked while the question waits: neither file can be used, and the text stays.
editor.Tap keyE ctrl
editor.Grant "copy.txt"
editor.Type "q"
editor.Tap keyE ctrl
editor.Grant "other.txt"
editor.Expect question
VfsScope.revoke harbor.Grant
editor.Tap keyEnter ctrl
editor.Refuse question
editor.Check "the lost file is not reported" (editor.Mentions "Not opened:")
expectText ("q" + doubled) "Editing*"
editor.Tap keyS ctrl
editor.Check "the revocation is not reported" (editor.Mentions "Not saved:")
expectText ("q" + doubled) "Blocked*"
picture "paste-revoke" editor
expectBytes harbor "copy.txt" doubled
expectBytes harbor "memo.txt" elsewhere
expectBytes harbor "other.txt" "OTHER words"
expectFiles harbor [ "copy.txt"; "memo.txt"; "other.txt" ]

transfer editor donor
expectDonorUntouched ()
donor.Close ()
finish editor harbor
PasteDesktop.shutdown desktop

// ---- A read-only inbox and a JFS2 work folder, in the same chooser ------------

let crossProvider () =
    let device, wipe = SparseRam.create 4096L 512 |> Option.get
    let volume =
        match Jfs2.format device |> Result.bind (fun () -> Jfs2.openVolume device Jfs2.anyRoom) with
        | Ok mounted -> mounted
        | Error e -> failwithf "JFS2 work folder: %A" e
    let location provider rights text =
        let root holder =
            VfsScope.issueRootGrant provider holder "" VfsScope.ReadWrite 65536L 16 |> expectOk "owner"
        let audit = root 10L
        VfsScope.mkdir audit "shared" |> expectOk "shared folder"
        VfsScope.write audit "private.txt" "private"B |> expectOk "private file"
        VfsScope.write audit "shared/memo.txt" (Encoding.ASCII.GetBytes (text: string)) |> expectOk "memo"
        let parent = root 11L
        let grant = VfsScope.narrow parent 12L "shared" rights 4096L 4 |> expectOk "chooser grant"
        audit, parent, grant
    let inbox, inboxOwner, incoming = location (VfsScope.createMemProvider ()) VfsScope.ReadOnly "original"
    let work, workOwner, outgoing = location (Jfs2.provider volume) VfsScope.ReadWrite "unrelated"
    let desk = PowerboxService.create [| "Inbox", incoming; "Work", outgoing |]
    let host = PowerboxService.localHost desk "F# editor"
    let w = start (Window ("two providers", NativeSession.create (Some host) None, 640, 400))
    let workFolder () =
        w.Click ">"
        w.Expect "Source 2 of 2: Work"
        w.Refuse "private.txt"
    let editCopy () =
        w.Tap keyE ctrl
        workFolder ()
        w.Grant "copy.txt"
    let editReceiver () =
        w.Tap keyO ctrlShift
        w.Tap keyDown 0
        w.Tap 106 0 // Right: request Edit in the receiver
        w.Expect "Can read and change this document"
        w.Tap keyEnter 0
        w.Expect "Esc Back"

    // A read grant cannot become an edit grant via either chooser.
    w.Tap keyO ctrl
    w.Refuse "private.txt"
    w.Grant "memo.txt"
    w.Tap keyO ctrlShift
    w.Tap keyDown 0
    w.Tap 106 0
    w.Expect "Can only read this document"
    w.Tap keyEnter 0
    w.Expect "Read-only"
    w.Type "x"
    w.Tap keyS ctrl
    w.Expect "original"
    w.Tap keyEsc 0

    // Copy the local edits to a different provider, with no implied reopen.
    w.Type "a"
    w.SaveAs "copy.txt"
    w.Expect "Saving is not available here. Choose another location."
    workFolder ()
    w.Expect "/copy.txt"
    picture "work-target" w
    w.Tap keyEnter 0
    w.Expect "No file"
    checkBytes work "shared/copy.txt" "aoriginal"
    checkBytes inbox "shared/memo.txt" "original"
    w.Tap keyO ctrlShift
    w.Refuse "Text viewer"

    // A withdrawn application choice cannot be answered on refocus.
    editCopy ()
    w.Tap keyO ctrlShift
    w.Expect "Text viewer"
    w.Focus false
    w.Focus true
    w.Settle ()
    w.Refuse "Text viewer"
    w.Refuse "Esc Back"

    // The receiver commits its own revision. Back must not present the
    // sender's old snapshot as current or silently read the new revision.
    editReceiver ()
    w.Type "b"
    w.Tap keyS ctrl
    w.Expect "Saved"
    checkBytes work "shared/copy.txt" "baoriginal"
    w.Tap keyEsc 0
    w.Expect "aoriginal"
    w.Expect "Blocked"
    w.Check "missing stale revision warning" (w.Mentions "File changed")
    w.Tap keyO ctrlShift
    w.Refuse "Text viewer"
    picture "receiver-return" w

    // A stale snapshot is still exportable, but replacing the same basename
    // must require fresh consent. Blur withdraws the pinned destination.
    w.Tap keyS ctrlShift
    workFolder ()
    w.Click "memo.txt"
    w.Click "Save"
    w.Expect "Replace the existing file?"
    w.Focus false
    w.Focus true
    w.Settle ()
    w.ExpectNoChooser ()
    checkBytes work "shared/memo.txt" "unrelated"
    checkBytes inbox "shared/memo.txt" "original"

    // A fresh, explicit replacement exports only the sender's visible bytes,
    // not the newer revision saved by the receiver or the Inbox namesake.
    w.Tap keyS ctrlShift
    workFolder ()
    w.Click "memo.txt"
    w.Click "Save"
    w.Expect "Source 2 of 2: Work"
    w.Expect "/memo.txt"
    picture "work-replace" w
    w.Click "Replace file"
    w.Expect "No file"
    checkBytes work "shared/memo.txt" "aoriginal"
    checkBytes work "shared/copy.txt" "baoriginal"
    checkBytes inbox "shared/memo.txt" "original"

    // An unrelated source can go away without revoking the Work grant.
    VfsScope.revoke inboxOwner
    editCopy ()
    w.Expect "baoriginal"
    w.Type "c"
    w.Tap keyE ctrl
    workFolder ()
    w.Grant "memo.txt"
    w.Expect question
    w.Focus false
    w.Focus true
    w.Strike keyEnter ctrl
    w.Settle ()
    w.Expect question
    w.Expect "cbaoriginal"
    w.Tap keyEsc 0
    w.Tap keyS ctrl
    w.Expect "Saved"
    w.Focus false
    VfsScope.revoke workOwner
    w.Focus true
    w.Settle ()
    w.Refuse "Saved"
    w.Expect "Blocked"
    w.Check "revoked grant still appears usable" (w.Mentions "Access ended")
    picture "work-revoked" w
    w.Tap keyO ctrlShift
    w.Refuse "Text viewer"
    w.Type "d"
    w.Tap keyS ctrl
    w.Expect "Blocked*"
    checkBytes work "shared/copy.txt" "cbaoriginal"
    checkBytes work "private.txt" "private"
    checkBytes inbox "private.txt" "private"
    w.Close ()
    PowerboxService.shutdown desk
    wipe ()

crossProvider ()
printfn "PASS: powerbox editor consent, isolation, save, conflict, replacement, revocation, Open With, clipboard and cross-provider handoff"
