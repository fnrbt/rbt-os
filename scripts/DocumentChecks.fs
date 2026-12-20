module DocumentChecks

open AppCanvas

// In-memory grant payload for the image and PDF codecs. Reopen from the
// serialized words, not another reference to a live document or history.
type private Words = { mutable Data: int[]; mutable Writes: int }

let private wordStore file =
    { Load = fun consume ->
        file.Data.Length > 0 &&
        consume { Size = file.Data.Length * 4
                  Word = fun i -> file.Data.[i / 4]
                  Text = fun () -> failwith "unexpected text read" }
      Save = fun size produce ->
        let payload = Array.zeroCreate<int> (size / 4)
        produce { Word = fun i n -> payload.[i / 4] <- n
                  Text = fun _ _ -> failwith "unexpected text write" }
        file.Data <- payload
        file.Writes <- file.Writes + 1
        true }

// Sample the final composited pixel, including overlapping layers.
let private sample (app: App) px py =
    let mutable pixel = -1
    let fill x y w h color =
        if x <= px && px < x + w && y <= py && py < y + h then pixel <- color
    app.Paint { Width = 480; Height = 320; Fill = fill; Text = fun _ _ _ _ -> () }
    pixel

let private image () =
    let file = { Data = [||]; Writes = 0 }
    let app = ImageApp.create ()
    app.Attach (wordStore file)
    let key code = app.Key code 0 |> ignore
    let drag x y dx dy =
        app.Pointer x y true |> ignore
        app.Pointer (x + dx) (y + dy) false |> ignore
    let red = 0xe85858
    let gold = 0xffcc33
    key 46
    let blank = sample app 130 130
    drag 100 100 80 80
    key 18
    key 3
    drag 100 100 80 80
    let goldOverRed = sample app 110 110 = red && sample app 140 140 = gold
    key 47
    // The corner is inside the oval's bounds but outside its ink. Move
    // the rectangle underneath it, and keep its order and selection.
    drag 102 102 40 0
    let moved = sample app 110 110 = blank && sample app 200 110 = red && sample app 155 140 = gold
    key 27
    let raised = sample app 155 140 = red
    key 32
    let copied = sample app 226 160 = red
    key 111
    let deleted = sample app 226 160 = blank
    key 44
    let restored = ImageApp.create ()
    restored.Attach (wordStore file)
    blank = 0xffffff && goldOverRed && moved && raised && copied && deleted &&
    sample restored 226 160 = red && sample restored 155 140 = red && sample restored 130 140 = gold

let private editor () =
    let app = EditorApp.create ()
    let mutable text = "ababa\naba"
    let mutable writes = 0
    app.Attach {
        Load = fun consume ->
            consume { Size = text.Length
                      Word = fun _ -> failwith "unexpected word read"
                      Text = fun () -> Some text }
        Save = fun size produce ->
            let mutable result = ""
            let append at chunk =
                if at <> result.Length then failwith "non-contiguous rope write"
                result <- result + chunk
            produce { Word = fun _ _ -> failwith "unexpected word write"
                      Text = append }
            if result.Length <> size then failwith "incomplete document"
            text <- result
            writes <- writes + 1
            true }
    let key code = app.Key code 0 |> ignore
    let ctrl code = app.Key code 1 |> ignore
    ctrl 35 // Ctrl+H: aba -> ab
    key 30; key 48; key 30; key 28
    key 30; key 48; ctrl 28
    let changed = text = "abba\nab" && writes = 1
    key 1; ctrl 44
    let undone = text = "ababa\naba" && writes = 2
    ctrl 34; key 3; key 28 // line 2
    ctrl 33; key 30; key 48; key 30; key 28
    key 61 // wrap to the first match
    key 1; key 45 // replace selection with x
    let wrapped = text = "xba\naba" && writes = 3
    ctrl 35; key 30; key 15; key 48; key 28 // a, Tab, b, Enter: replace one
    changed && undone && wrapped && text = "xbb\naba" && writes = 4

let pdf (pages: PdfPages.Page[]) =
    let file = { Data = [| PdfPages.size; 2; 1; 0 |]; Writes = 0 }
    let app = PdfApp.create pages
    app.Attach (wordStore file)
    let key code = app.Key code 0 |> ignore
    let legacy = sample app 8 40 = 0xffffff
    let before = file.Writes
    app.Pointer 190 240 true |> ignore
    app.Pointer 190 220 true |> ignore
    app.Pointer 190 200 true |> ignore
    let delayed = file.Writes = before
    app.Pointer 190 180 false |> ignore
    let page = pages.[1]
    let scale = (464 * 20000 + page.Width - 1) / page.Width
    let range = page.Height * scale / 20000 - 272
    let scrolled = file.Writes = before + 1 && file.Data.[5] = (60 * 10000 + range / 2) / range
    let y = file.Data.[5]
    key 48 // bookmark
    key 34; key 5; key 28 // reject page 4
    let rejected = file.Writes = before + 2
    key 14; key 4; key 28 // correct to 3
    let turned = file.Data.[1] = 3 && file.Data.[5] = 0
    key 33 // fit page
    let reopened = PdfApp.create pages
    reopened.Attach (wordStore file)
    let fit = sample reopened 8 40 = 0x526174
    reopened.Key 36 0 |> ignore
    let jumped = sample reopened 8 40 = 0xffffff
    reopened.Key 31 1 |> ignore
    legacy && delayed && scrolled && rejected && turned && fit && jumped &&
    file.Data.[1] = 2 && file.Data.[2] = 1 && file.Data.[5] = y

let main () =
    let pages = Array.init 3 (fun i ->
        { PdfPages.Label = string (i + 1); Width = 10; Height = 20; Runs = Array.create 20 126uy } : PdfPages.Page)
    if editor () && image () && pdf pages then 42 else 0
