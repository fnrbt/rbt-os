// End-to-end test of an emitted Write bundle, through its real control page.
// Run by test.sh from tools/managed-rbo: WriteTests BUNDLE [SCREENSHOT.ppm]
module WriteTests

open System
open System.IO
open System.Runtime.InteropServices
open Js.Runtime.NativeHostLayout
open Js.NativeHostBackend.NativeHeapHost
open ManagedRbo.Compile
open ManagedRbo.Image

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
let paper, selection = 0xfbf8f1, 0xecdcbc // Window.fs
let inter =
    let read name = File.ReadAllBytes("../../assets/fonts/" + name)
    Some (read "Inter-Regular.ttf", read "Inter-SemiBold.ttf")

type Guest(faces, disk: byte[][]) =
    let semispace = 16 * 1024 * 1024 // as PkgAppHost
    let heap = new NativeHeap(semispace, permBytes = plan.Layout.LiteralSize)
    let page = Marshal.AllocHGlobal(8192 + w * h * 4)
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
    do
        image.Initialize heap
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
    /// Low 24 bits of every pixel.
    member _.Paint() =
        Marshal.WriteInt64(page, 0, int64 pixels)
        put [ 8, w * 4; 12, w; 16, h ]
        expect "paint" 1L (call (ShellWire.pack 2 (int64 page)))
        let frame = Array.zeroCreate<int> (w * h)
        Marshal.Copy(pixels, frame, 0, frame.Length)
        frame |> Array.map (fun p -> p &&& 0xffffff)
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
    member g.Type(text: string) =
        for c in text do
            if c = '\n' then g.Key(28, 0, 0) else g.Key((if c = ' ' then 57 else 30), 0, int c)
    member g.Focus inside = expect "focus" 1L (g.Send(0x05000000 ||| (if inside then 1 else 0), 0, 0, 0, 0))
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
        args |> Array.tryItem 1 |> Option.iter (fun path ->
            use file = File.Create path
            let header: byte[] = Text.Encoding.ASCII.GetBytes(sprintf "P6\n%d %d\n255\n" w h)
            file.Write(header, 0, header.Length)
            let rgb: byte[] = Array.zeroCreate (3 * w * h)
            for i = 0 to typed.Length - 1 do
                rgb.[3 * i] <- byte (typed.[i] >>> 16)
                rgb.[3 * i + 1] <- byte (typed.[i] >>> 8)
                rgb.[3 * i + 2] <- byte typed.[i]
            file.Write(rgb, 0, rgb.Length))
        differ "typed text" (body blank) (body typed)
        differ "title and buttons" (toolbar blank) (toolbar typed)
        // Lines on a 24px pitch: a heading, four lines, then one line soft-wrapped onto two.
        let line n = rows (76 + n * 24) (100 + n * 24) typed
        for n in [ 0; 2; 3; 4; 5; 7; 8 ] do
            if count paper (line n) = w * 24 then failwithf "Line %d is empty" n
        for n in [ 1; 6 ] do
            expect "Enter leaves an empty line" (w * 24) (count paper (line n))
        expect "text margin" true (Array.forall (fun y -> typed.[y * w + 30] = paper) [| 76 .. 387 |])
        let shades = line 0 |> Array.distinct
        if shades.Length < 12 then failwithf "Text is not antialiased: %d shades" shades.Length
        if Array.min shades > 0x404040 then failwith "Text has no solid ink"

        // Deleting the last character after a space leaves the caret at the end.
        g.Type " x"
        g.Key(14, 0, 0) // Backspace
        let spaced = body (g.Paint())
        differ "caret after the space" (body typed) spaced
        expect "no selection after Backspace" 0 (count selection spaced)
        g.Key(14, 0, 0)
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

try run ()
finally image.Release()
printfn "PASS managed Write: typing, selection, clipboard, undo, refused and durable saves, reopen, Inter"
