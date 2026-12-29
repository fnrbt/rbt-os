// End-to-end test of an emitted Write bundle, through its real control page.
// Run by test.sh from tools/managed-rbo: WriteTests BUNDLE [SCREENSHOT.ppm]
// The second screenshot, with mixed scripts, goes to SCREENSHOT-ime.ppm.
module WriteTests

open System
open System.IO
open System.Runtime.InteropServices
open Js.Runtime.NativeHostLayout
open Js.NativeHostBackend.NativeHeapHost
open ManagedRbo.Compile
open ManagedRbo.Image
module W = WindowWire

// F# runs an executable's module initializers from its entry point, so a program that
// references ManagedRbo.dll as a library enters it once. No arguments: usage error.
try ManagedRbo.Test.main [||] |> ignore
with Failure "Use tools/managed-rbo/run.sh" -> ()

let expect what expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" what expected actual
let differ what a b = if a = b then failwithf "%s: nothing changed" what

let args = Environment.GetCommandLineArgs() |> Array.skip 1
let bundle = File.ReadAllBytes args.[0]
expect "RBP1 magic" appPkgMagic (Rbo.wordAt bundle 0)
let plan =
    match ManagedLink.prepareSingle appPkgEntry bundle 16 (Array.init 3 (fun i -> Rbo.wordAt bundle (4 + i * 4))) with
    | Some plan -> plan
    | None -> failwith "Rejected Write bundle"
let image = Image(plan)

let w, h = 640, 440
let paper, selection, clause, accent = 0xfbf8f1, 0xecdcbc, 0xf3d9c9, 0xb0552f // Window.fs
let atlas = File.ReadAllBytes "../../lib/graphics/UiTextData.bin"
let scalars (text: string) = [ for rune in text.EnumerateRunes() -> rune.Value ]
let inter =
    let read name = File.ReadAllBytes("../../assets/fonts/" + name)
    Some (read "Inter-Regular.ttf", read "Inter-SemiBold.ttf")

type Guest(faces, disk: byte[][]) =
    let semispace = 16 * 1024 * 1024 // as PkgAppHost
    let heap = new NativeHeap(semispace, permBytes = plan.Layout.LiteralSize)
    let page = Marshal.AllocHGlobal(8192 + 1280 * 960 * 4)
    let mutable width = w
    let mutable height = h
    let scratch, pixels = page + 4096n, page + 8192n
    let put values = values |> List.iter (fun (offset, value: int) -> Marshal.WriteInt32(page, offset, value))
    let call word =
        let result = image.Run(heap, word)
        expect "guest exception" 0L (heap.Read NativeHost.EntryThrew)
        result
    // Serve block requests; refuse the first one of kind `reject` (0 refuses none).
    let settle reject word =
        let mutable result = call word
        let mutable refused = false
        let mutable trace = ""
        while result > 1L do
            if trace.Length > 512 then failwith "Excessive document I/O"
            let kind, id = int (result >>> 32), int result
            let ok = refused || kind <> reject
            if not ok then refused <- true
            match kind with
            | 2 ->
                trace <- trace + "R"
                if ok then Marshal.Copy(disk.[id], 0, scratch, 4096)
            | 3 ->
                trace <- trace + "W"
                if ok then Marshal.Copy(scratch, disk.[id], 0, 4096)
            | 4 when id = 0 -> trace <- trace + "F"
            | _ -> failwithf "Unexpected guest request %x" result
            result <- call (ShellWire.pack 4 (if ok then 1L else 0L))
        result, trace
    let hosted = ResizeArray<int * int * int>()
    // NativeWindowHost.paintText, with the atlas from its file.
    let paintText (frame: int[]) =
        hosted.Clear()
        let mutable clip = W.rect W.clipTag 0 0 width height
        let mutable color = 0
        let mutable total = 0
        let mutable more = true
        while more do
            put [ 0, total ]
            let count = int (call (ShellWire.pack 9 (int64 page)))
            if count < 0 || count > 511 || total + count > W.maxCommands then failwithf "Glyph batch of %d" count
            for i = 0 to count - 1 do
                let word = Marshal.ReadInt64(page, 8 + i * 8)
                let kind = W.tag word
                if kind = W.brushTag && uint32 (word >>> 24) = 0u then color <- int word &&& 0xffffff
                elif kind = W.clipTag && W.width word > 0 && W.height word > 0 &&
                     W.x word + W.width word <= width && W.y word + W.height word <= height then clip <- word
                elif kind = W.textGlyphTag && W.validScalar (int word &&& 0xffffff) then
                    let scalar, x, y, ink = int word &&& 0xffffff, W.first word, W.second word, color
                    let left, top = W.x clip, W.y clip
                    hosted.Add((x, y, scalar))
                    UiTextRaster.draw (fun at -> int atlas.[at]) atlas.Length scalar x y
                        left top (left + W.width clip) (top + W.height clip)
                        (fun px py coverage ->
                            if coverage > 0 then
                                let at = py * width + px
                                frame.[at] <- if coverage = 255 then ink else UiTextBlend.blend ink frame.[at] coverage)
                else failwithf "Rejected glyph command %x" word
            total <- total + count
            more <- count > 0
    do
        image.Initialize heap
        expect "can resize" 1L (call (ShellWire.pack 10 0L))
        expect "size accepted before Init" 1L (call (ShellWire.pack 10 (600L ||| (710L <<< 16))))
        expect "size refused before Init" 0L (call (ShellWire.pack 10 (1281L ||| (710L <<< 16))))
        let adopted =
            ShellWire.offerFaces faces (fun role data offset count ->
                put [ 0, role; 4, data.Length; 8, offset; 12, count ]
                Marshal.Copy(data, offset, page + nativeint ShellWire.FaceHeaderBytes, count)
                int (call (ShellWire.pack 5 (int64 page))))
        expect "faces adopted" (Option.isSome faces) adopted
        Marshal.Copy(Array.zeroCreate<byte> 4096, 0, page, 4096)
        put [ 0, w; 4, h; 8, 1; 12, disk.Length ]
        Marshal.WriteInt64(page, 88, int64 scratch)
        expect "init" 1L (fst (settle 0 (ShellWire.pack 1 (int64 page))))
    member _.Compact() =
        let before = heap.GcCount
        let live = call (CompositWire.request CompositWire.Collect 0 0)
        expect "collection" (before + 1L) heap.GcCount
        if live <= 0L || live >= int64 semispace then failwithf "Live bytes %d" live
    /// x, y and scalar of the glyphs that the host added to the last frame.
    member _.Hosted = List.ofSeq hosted
    /// The payload of Resize as is. The reply is never a block request.
    member _.ResizeWord(payload: int64) : int64 = call (ShellWire.pack 10 payload)
    member g.Resize(newWidth: int, newHeight: int) =
        expect "resize" 1L (g.ResizeWord(int64 newWidth ||| (int64 newHeight <<< 16)))
        width <- newWidth
        height <- newHeight
    /// The reply to a Paint of any size, and whether it wrote the first pixel.
    member _.TryPaint(paintWidth: int, paintHeight: int) : int64 * bool =
        Marshal.WriteInt64(page, 0, int64 pixels)
        Marshal.WriteInt32(pixels, 0x12345678)
        put [ 8, paintWidth * 4; 12, paintWidth; 16, paintHeight ]
        let reply = call (ShellWire.pack 2 (int64 page))
        reply, Marshal.ReadInt32 pixels <> 0x12345678
    /// Low 24 bits of every pixel, with the host's glyphs.
    member g.Paint() =
        expect "paint" (1L, true) (g.TryPaint(width, height))
        let frame = Array.zeroCreate<int> (width * height)
        Marshal.Copy(pixels, frame, 0, frame.Length)
        let frame = frame |> Array.map (fun p -> p &&& 0xffffff)
        paintText frame
        frame
    member _.Input(scalar, x, y, mods, printable, reject) =
        put [ 0, scalar; 4, x; 8, y; 12, mods; 16, printable ]
        settle reject (ShellWire.pack 6 (int64 page))
    member g.Send(scalar, x, y, mods, printable) =
        let result, trace = g.Input(scalar, x, y, mods, printable, 0)
        expect "no document I/O" "" trace
        result
    member g.Key(code, mods, printable) =
        expect (sprintf "key %d" code) 1L (g.Send(0x01010000 ||| code, 0, 0, mods, printable))
        expect "key release" 0L (g.Send(0x01000000 ||| code, 0, 0, mods, 0))
    /// One WindowWire word, as NativeInput sends it.
    member _.Text(word: int64) : int64 =
        Marshal.WriteInt64(page, 0, word)
        call (ShellWire.pack 8 (int64 page))
    member g.Snapshot(preedit: string, first: int, last: int, commit: string) : int64 =
        for field, text in [ 0, preedit; 1, commit ] do
            for octet in Text.Encoding.UTF8.GetBytes text do
                expect "text byte" W.idle (g.Text(W.textByte field (int octet)))
        g.Text(W.textRange first last)
    member g.Compose(preedit, first, last, commit) =
        expect "composition" W.redraw (g.Snapshot(preedit, first, last, commit))
    member g.Edit command = expect (sprintf "edit %x" command) W.redraw (g.Text(W.edit command))
    /// Keys that the input method passes on, one commit each.
    member g.Type(text: string) =
        for rune in text.EnumerateRunes() do
            if rune.Value = 10 then g.Edit 13 else g.Compose("", 0, 0, rune.ToString())
    /// As NativeInput.focus and refresh: a new session starts with an empty snapshot.
    member g.Focus(inside: bool) =
        expect "focus" W.redraw (g.Text(W.focus (if inside then 1 else 0)))
        if inside then
            expect "text target" W.caretTag (W.tag (g.Text W.textTarget))
            expect "initial empty snapshot" W.idle (g.Snapshot("", 0, 0, ""))
        else expect "no text target" W.textInactive (g.Text W.textTarget)
    member g.Move(x, y) = g.Send(0x02000000 ||| (y <<< 12) ||| x, x, y, 0, 0)
    member g.Press(x, y) = expect "press" 1L (g.Send(0x03010110, x, y, 0, 0))
    member g.Release(x, y, reject) = g.Input(0x03000110, x, y, 0, 0, reject)
    interface IDisposable with
        member _.Dispose() =
            Marshal.FreeHGlobal page
            (heap :> IDisposable).Dispose()

let rows first last (frame: int[]) = Array.sub frame (first * w) ((last - first) * w)
let body = rows 76 388
let toolbar = rows 0 54
let footer = rows 407 h
let count color = Array.filter ((=) color) >> Array.length
let ctrl, shift = 0x01, 0x02

let screenshot (path: string) (frame: int[]) =
    use file = File.Create path
    let header: byte[] = Text.Encoding.ASCII.GetBytes(sprintf "P6\n%d %d\n255\n" w h)
    file.Write(header, 0, header.Length)
    let rgb: byte[] = Array.zeroCreate (3 * w * h)
    for i = 0 to frame.Length - 1 do
        rgb.[3 * i] <- byte (frame.[i] >>> 16)
        rgb.[3 * i + 1] <- byte (frame.[i] >>> 8)
        rgb.[3 * i + 2] <- byte frame.[i]
    file.Write(rgb, 0, rgb.Length)

let antialiased what (pixels: int[]) =
    let shades = Array.distinct pixels
    if shades.Length < 12 then failwithf "%s is not antialiased: %d shades" what shades.Length
    if Array.min shades > 0x404040 then failwithf "%s has no solid ink" what

let prose =
    "The morning ferry\n\n" +
    "The harbour was still dark when the first boats came in,\n" +
    "their lamps strung low over the water. Nobody spoke much.\n" +
    "We drank our coffee standing up and watched the light\n" +
    "arrive slowly, one roof at a time.\n\n" +
    // Long enough to soft-wrap once.
    "By seven the fog had lifted, and the whole town looked freshly washed, as if it had been waiting for us."

let run () =
    let disk = Array.init 64 (fun _ -> Array.zeroCreate<byte> 4096)
    let saved =
        use g = new Guest(inter, disk)
        let blank = g.Paint()
        expect "blank page" (w * (388 - 76)) (count paper (body blank))
        expect "unfocused keys are ignored" 0L (g.Send(0x0101001e, 0, 0, 0, int 'a'))
        g.Focus true
        g.Type prose
        g.Compact()
        let typed = g.Paint()
        args |> Array.tryItem 1 |> Option.iter (fun path -> screenshot path typed)
        expect "Inter needs no host glyphs" [] g.Hosted
        differ "typed text" (body blank) (body typed)
        differ "title and buttons" (toolbar blank) (toolbar typed)
        // Lines on a 24px pitch: a heading, four lines, then one line soft-wrapped onto two.
        let line n = rows (76 + n * 24) (100 + n * 24) typed
        for n in [ 0; 2; 3; 4; 5; 7; 8 ] do
            if count paper (line n) = w * 24 then failwithf "Line %d is empty" n
        for n in [ 1; 6 ] do
            expect "Enter leaves an empty line" (w * 24) (count paper (line n))
        expect "text margin" true (Array.forall (fun y -> typed.[y * w + 30] = paper) [| 76 .. 387 |])
        antialiased "Text" (line 0)

        // Deleting the last character after a space leaves the caret at the end.
        g.Type " x"
        g.Edit 8 // Backspace
        let spaced = body (g.Paint())
        differ "caret after the space" (body typed) spaced
        expect "no selection after Backspace" 0 (count selection spaced)
        g.Edit 8
        expect "Backspace restores text and caret" true (body typed = body (g.Paint()))

        // Either Alt or Meta makes a chord the host's, even with a printable.
        for mods in [ 0x04; 0x40; 0x08; 0x80; ctrl ||| 0x04; ctrl ||| 0x08 ] do
            for code, printable in [ 30, int 'a'; 14, 0; 44, int 'z' ] do
                expect (sprintf "chord %x+%d" mods code) 0L (g.Send(0x01010000 ||| code, 0, 0, mods, printable))
        expect "chords change nothing" true (body typed = body (g.Paint()))

        // A refused write is reported, commits nothing and keeps the text.
        let result, trace = g.Input(0x0101001f, 0, 0, ctrl, 0, 3)
        expect "refused save" 1L result
        expect "refused at the first write" 'W' (Seq.last trace)
        expect "disk untouched" true (disk |> Array.forall (Array.forall ((=) 0uy)))
        let failed = g.Paint()
        differ "save error" (footer typed) (footer failed)
        expect "text survives a refused save" (body typed) (body failed)
        let result, trace = g.Input(0x0101001f, 0, 0, ctrl, 0, 0)
        expect "Ctrl+S" 1L result
        expect "durable save" true (trace.Contains "W" && trace.EndsWith "F")
        let done' = g.Paint()
        differ "acknowledgment after an error" (footer failed) (footer done')
        differ "acknowledgment after an edit" (footer typed) (footer done')

        g.Press(33, 88)
        expect "drag" 1L (g.Move(150, 88))
        expect "drop" (1L, "") (g.Release(150, 88, 0))
        let dragged = g.Paint()
        if count selection (body dragged) < 1000 then failwith "Drag selected nothing"
        expect "selection stays on its line" 0 (count selection (rows 100 388 dragged))
        g.Key(46, ctrl, 0)  // C
        g.Key(107, ctrl, 0) // End
        g.Key(47, ctrl, 0)  // V
        differ "paste" (body typed) (body (g.Paint()))
        g.Key(44, ctrl, 0)  // Z

        g.Key(30, ctrl, 0)  // A
        let selected = g.Paint()
        g.Type "X"
        let replaced = g.Paint()
        differ "replace all" (body selected) (body replaced)
        expect "only one line remains" (w * 288) (count paper (rows 100 388 replaced))
        g.Compact()
        g.Key(44, ctrl, 0)
        let undone = g.Paint()
        expect "undo restores text and selection" (body selected) (body undone)
        expect "undo returns to the saved text" (footer selected) (footer undone)
        g.Key(44, ctrl ||| shift, 0)
        expect "redo" (body replaced) (body (g.Paint()))
        g.Key(44, ctrl, 0)
        g.Key(102, ctrl, 0) // Home
        g.Focus false
        body (g.Paint())

    let reopen faces =
        use g = new Guest(faces, disk)
        body (g.Paint())
    expect "reopened text" saved (reopen inter)
    let noto = reopen None
    if count paper noto = noto.Length then failwith "Missing Noto text"
    differ "delivered body face" noto saved

    // The Save button follows the same path as Ctrl+S.
    let edited =
        use g = new Guest(inter, disk)
        g.Focus true
        g.Type "New "
        g.Press(576, 27)
        let result, trace = g.Release(576, 27, 0)
        expect "Save button" 1L result
        expect "Save button writes" true (trace.Contains "W")
        g.Focus false
        body (g.Paint())
    differ "edited text" saved edited
    expect "reopened edit" edited (reopen inter)

let blankDisk () = Array.init 64 (fun _ -> Array.zeroCreate<byte> 4096)
/// Full-width glyphs from (x, y) on. The first editor row of the host's strikes is at
/// 79: 3px down in a row at 76, since its baseline is 14 and the page's is 17.
let glyphsAt x y text = scalars text |> List.mapi (fun i scalar -> x + 16 * i, y, scalar)
let inEditor (g: Guest) = g.Hosted |> List.filter (fun (_, y, _) -> y >= 76)
let inTitle (g: Guest) = g.Hosted |> List.filter (fun (_, y, _) -> y < 54)
let columns first last (frame: int[]) =
    [| for y in 76 .. 99 do for x in first .. last - 1 -> frame.[y * w + x] |]
let target x y width = W.rect W.caretTag x y width 24

let ime () =
    let disk = blankDisk ()
    let saved, savedGlyphs =
        use g = new Guest(inter, disk)
        let refused () =
            for word in [ W.textByte 1 65; W.textDone; W.edit 8; W.edit W.editTab ] do
                expect "text without focus" W.fault (g.Text word)
        expect "opts in without focus" W.textInactive (g.Text W.textTarget)
        refused ()
        g.Press(40, 88)
        expect "release" (1L, "") (g.Release(40, 88, 0))
        expect "a press alone gives no focus" W.textInactive (g.Text W.textTarget)
        let blurred = g.Paint()
        g.Focus true
        let empty = g.Paint()
        expect "caret of an empty page" (target 32 76 1) (g.Text W.textTarget)
        expect "focus leaves the footer alone" true (footer blurred = footer empty)

        // A preedit is shown, but is not in the document.
        g.Compose("にほんご", 0, 0, "")
        expect "area of the preedit" (target 32 76 64) (g.Text W.textTarget)
        expect "preedit title" (toolbar empty) (toolbar (g.Paint()))
        expect "preedit glyphs" (glyphsAt 32 79 "にほんご") g.Hosted

        // The active clause is given in UTF-8 bytes.
        g.Compose("日本語を話す", 12, 18, "")
        let active = g.Paint()
        let clauseAt = [ for i in 0 .. active.Length - 1 do if active.[i] = clause then yield i % w, i / w ]
        expect "active clause" true
            (clauseAt.Length > 100 && clauseAt |> List.forall (fun (x, y) -> x >= 96 && x < 128 && y >= 76 && y < 100))
        expect "underlined preedit" true (Array.forall (fun x -> active.[98 * w + x] = accent) [| 32 .. 127 |])

        // Confirm the first clause only, then the rest.
        g.Compose("話す", 0, 6, "日本語を")
        g.Compact()
        expect "area of the rest" (target 96 76 32) (g.Text W.textTarget)
        g.Paint() |> ignore
        expect "partial commit" (glyphsAt 32 79 "日本語を話す") (inEditor g)
        expect "title of the committed text" (glyphsAt 32 18 "日本語を") (inTitle g)
        g.Compose("", 0, 0, "話す")
        expect "caret after the commit" (target 128 76 1) (g.Text W.textTarget)
        let committed = g.Paint()
        expect "no underline is left" 0 (count accent (rows 98 99 committed) - 2) // the caret
        antialiased "Japanese" (columns 32 126 committed)
        let shows what text =
            g.Paint() |> ignore
            expect what (glyphsAt 32 79 text) (inEditor g)
        g.Key(44, ctrl, 0)
        shows "undo the last clause" "日本語を"
        g.Key(44, ctrl, 0)
        shows "undo the first clause" ""
        g.Key(44, ctrl ||| shift, 0)
        g.Key(44, ctrl ||| shift, 0)
        expect "redo both clauses" (body committed) (body (g.Paint()))

        // An empty snapshot, as when the host switches sources, drops the composition,
        // not the text.
        g.Compose("かな", 0, 0, "")
        differ "preedit" (body committed) (body (g.Paint()))
        expect "cancel" W.redraw (g.Snapshot("", 0, 0, ""))
        let cancelled = g.Paint()
        expect "cancelling drops the preedit" (body committed) (body cancelled)
        expect "cancelling leaves the footer alone" true (footer committed = footer cancelled)
        expect "nothing new" W.idle (g.Snapshot("", 0, 0, ""))

        // Direct Cyrillic is in Inter, and is undone by words.
        g.Type " "
        let spaced = g.Paint()
        g.Type "Привет"
        let russian = g.Paint()
        expect "Cyrillic needs no host glyphs" (glyphsAt 32 79 "日本語を話す") (inEditor g)
        antialiased "Cyrillic" (columns 132 180 russian)
        g.Key(44, ctrl, 0)
        expect "undo a word" (body spaced) (body (g.Paint()))
        g.Key(44, ctrl, 0)
        expect "undo a space" (body cancelled) (body (g.Paint()))
        g.Key(44, ctrl ||| shift, 0)
        g.Key(44, ctrl ||| shift, 0)
        expect "redo a word" (body russian) (body (g.Paint()))

        // Blur drops both a composition and half a snapshot.
        g.Compose("ねこ", 0, 0, "")
        expect "half a snapshot" W.idle (g.Text(W.textByte 1 0xe3))
        g.Focus false
        refused ()
        g.Focus true
        expect "blur drops the preedit" (body russian) (body (g.Paint()))

        // Navigation, and a composition over a selection.
        g.Edit W.editHome
        expect "Home" (target 32 76 1) (g.Text W.textTarget)
        g.Edit W.editRight
        expect "Right" (target 48 76 1) (g.Text W.textTarget)
        g.Key(106, shift, 0)
        let selected = g.Paint()
        expect "Shift+Right selects" true (count selection (body selected) > 50)
        g.Compose("ん", 0, 0, "")
        g.Paint() |> ignore
        expect "preedit over a selection" (glyphsAt 32 79 "日ん語を話す") (inEditor g)
        g.Compose("", 0, 0, "")
        expect "cancel restores the selection" (body selected) (body (g.Paint()))
        expect "Escape alone" W.idle (g.Text(W.edit 27))
        g.Compose("か", 0, 0, "")
        g.Press(33, 88)
        expect "release" (1L, "") (g.Release(33, 88, 0))
        shows "a press ends the composition" "日本語を話す"
        g.Edit W.editEnd

        g.Type "𠮷"
        g.Paint() |> ignore
        expect "supplementary glyph" true (inEditor g |> List.exists (fun (_, _, scalar) -> scalar = 0x20bb7))
        g.Edit 8
        expect "Backspace removes both halves" (body russian) (body (g.Paint()))

        let result, trace = g.Input(0x0101001f, 0, 0, ctrl, 0, 0)
        expect "Ctrl+S" 1L result
        expect "durable save" true (trace.Contains "W" && trace.EndsWith "F")
        g.Focus false
        let frame = g.Paint()
        body frame, g.Hosted
    use g = new Guest(inter, disk)
    expect "reopened scripts" saved (body (g.Paint()))
    expect "reopened glyphs" savedGlyphs g.Hosted

    // Malformed text changes nothing.
    g.Focus true
    let before = g.Paint()
    for stream in [ [ 0x80 ]; [ 0xc1 ]; [ 0xf5 ]; [ 0xe0; 0x80; 0x80 ]; [ 0xed; 0xa0; 0x80 ] ] do
        let replies = stream |> List.map (fun octet -> g.Text(W.textByte 1 octet))
        expect "malformed UTF-8" (List.replicate (stream.Length - 1) W.idle @ [ W.fault ]) replies
    for words in [ [ W.textByte 1 0xe3; W.textDone ]        // truncated
                   [ W.textByte 1 65; W.textByte 0 65 ]     // out of order
                   [ W.textByte 0 65; W.textRange 0 2 ]     // past the end
                   // The low 32 bits are reserved.
                   [ W.textDone ||| 1L ]; [ W.textDone ||| 5L ]; [ W.textDone ||| 0x80000000L ]
                   [ W.textByte 1 65; W.textDone ||| 3L ]
                   [ W.textByte 0 65; W.textRange 0 1 ||| 3L ]
                   [ W.next ] ] do
        expect "malformed snapshot" W.fault (words |> List.map g.Text |> List.last)
    expect "malformed text is dropped" (body before) (body (g.Paint()))

// More glyphs than one page holds: 72 halfwidth cells a row, and the last 13 of 14 rows.
let batches () =
    use g = new Guest(inter, blankDisk ())
    g.Focus true
    for _ in 1 .. 3 do g.Compose("", 0, 0, String.replicate 320 "ｱ")
    g.Paint() |> ignore
    expect "glyphs in two batches" (12 * 72 + 24) (inEditor g).Length
    expect "caret on the last row" (target (32 + 24 * 8) (76 + 12 * 24) 1) (g.Text W.textTarget)

let resizing () =
    let disk = blankDisk ()
    let pack width height = int64 width ||| (int64 height <<< 16)
    let badSizes =
        [ pack 0 440; pack 640 0; pack 1281 440; pack 640 961; pack 1920 1080; pack 65535 65535
          (1L <<< 32) ||| pack 640 440; -1L ]
    // Without the toolbar, which shows the undo history. That is not stored.
    let below (frame: int[]) = Array.skip (600 * 54) frame
    let saved =
        use g = new Guest(inter, disk)
        // An older host changes the size with Paint alone.
        expect "resize by painting" (1L, true) (g.TryPaint(600, 710))
        g.Focus true
        g.Type prose
        g.Press(33, 88)
        expect "drag" 1L (g.Move(150, 88))
        expect "drop" (1L, "") (g.Release(150, 88, 0))
        let before = g.Paint()
        let caret = g.Text W.textTarget
        if count selection before < 1000 then failwith "Nothing is selected"
        let mutable oldW = w
        let mutable oldH = h
        for _ in 1 .. 3 do
            let mutable spine: int[] = [||] // the 550x720 frame from before 24x24
            for newW, newH in [ 600, 710; 320, 240; 1280, 960; 240, 180; 550, 720; 24, 24; 550, 720; 600, 710; w, h ] do
                let what = sprintf "%dx%d: " newW newH
                g.Resize(newW, newH)
                // The new layout holds before the first Paint.
                let area = g.Text W.textTarget
                expect (what + "caret") W.caretTag (W.tag area)
                expect (what + "caret inside the window") true
                    (W.width area > 0 && W.height area > 0 &&
                     W.x area + W.width area <= newW && W.y area + W.height area <= newH)
                expect (what + "late frame") (0L, false) (g.TryPaint(oldW, oldH))
                for bad in badSizes do expect (what + "bad size") 0L (g.ResizeWord bad)
                expect (what + "still resizable") 1L (g.ResizeWord 0L)
                expect (what + "same caret") area (g.Text W.textTarget)
                let frame = g.Paint()
                if newW >= 240 then
                    let edge y = frame.[y * newW] = paper && frame.[y * newW + newW - 1] = paper
                    expect (what + "side margins") true (Array.forall edge [| 0 .. newH - 1 |])
                    expect (what + "selection") true (count selection frame > 0)
                if newW = 550 then
                    let caretAt y = frame.[y * newW + W.x area] = accent
                    expect (what + "visible caret") true
                        (Array.exists caretAt [| W.y area .. W.y area + W.height area - 1 |])
                    if spine.Length = 0 then spine <- frame
                    else expect (what + "same frame after 24x24") true (frame = spine)
                oldW <- newW
                oldH <- newH
            g.Compact()
            expect "restored caret" caret (g.Text W.textTarget)
            expect "restored frame" true (g.Paint() = before)
        g.Resize(600, 710)
        let selected = below (g.Paint())
        g.Type "X"
        differ "typing over the selection" selected (below (g.Paint()))
        g.Key(44, ctrl, 0)
        expect "undo restores text and selection" true (selected = below (g.Paint()))
        expect "resizing stores nothing" true (disk |> Array.forall (Array.forall ((=) 0uy)))
        let result, trace = g.Input(0x0101001f, 0, 0, ctrl, 0, 0)
        expect "Ctrl+S" 1L result
        expect "durable save" true (trace.Contains "W" && trace.EndsWith "F")
        g.Key(102, ctrl, 0) // Home
        g.Focus false
        below (g.Paint())
    let stored = disk |> Array.map Array.copy
    use reopened = new Guest(inter, disk)
    reopened.Resize(600, 710)
    expect "reopened at the new size" true (saved = below (reopened.Paint()))
    expect "reopening stores nothing" true (disk = stored)

    // A composition outlives a resize.
    use g = new Guest(inter, blankDisk ())
    g.Focus true
    g.Compose("にほん", 0, 0, "")
    for newW, newH in [ 600, 710; w, h ] do
        g.Resize(newW, newH)
        expect "area of the preedit" (target 32 76 48) (g.Text W.textTarget)
        g.Paint() |> ignore
        expect "preedit after a resize" (glyphsAt 32 79 "にほん") (inEditor g)

let mixed (path: string) =
    use g = new Guest(inter, blankDisk ())
    g.Focus true
    g.Type
        ("Заметки · Notes · 日本語\n\n" +
         "Привет, мир! Сегодня хорошая погода.\n" +
         "今日は京都で桜を見ました。\n" +
         "The harbour was quiet. 港は静かでした。\n\n")
    g.Compose("明日は天気がいいです", 9, 18, "")
    let name = Path.GetFileNameWithoutExtension path + "-ime" + Path.GetExtension path
    screenshot (Path.Combine(Path.GetDirectoryName path, name)) (g.Paint())

try
    run ()
    ime ()
    batches ()
    resizing ()
    args |> Array.tryItem 1 |> Option.iter mixed
finally image.Release()
printfn "PASS managed Write: typing, selection, clipboard, undo, refused and durable saves, reopen, Inter, input method text, resizing"
