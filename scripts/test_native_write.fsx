#load "../lib/protocols/GraphicsCaps.fs"
#load "../lib/protocols/WindowWire.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../lib/graphics/Window.fs"
#load "../lib/graphics/UiTextMetrics.fs"
#load "../../rbt-wisp/CandidatePanel.fs"
#load "../../rbt-ime/CandidateView.fs"
#load "../user/apps/Candidate.fs"
#load "../../rbt-platform/src/TextInputContract.fs"
#load "../../rbt-platform/src/NativeWindow.fs"
#load "../../rbt-wisp/native/Reactive.fs"
#load "../../rbt-wisp/TextInput.fs"
#load "../../rbt-wisp/native/Controls.fs"
#load "../../rbt-wisp/tk86/Button.fs"
#load "../../rbt-wisp/tk86/Editors.fs"
#load "../../rbt-wisp/native/NativeHost.fs"
#load "../../rbt-wisp/demo/Write/App.fs"
#load "../user/apps/Write.fs"

module W = WindowWire
let check expected actual = if expected <> actual then failwithf "expected %A; got %A" expected actual
let app = Actor.create ()
let send word response = app word |> check response
let origin = Write.Margin + 3 // Tk focus ring, bevel and text pad
let pitch = UiTextMetrics.lineHeight
let area actor x y w h = actor W.textTarget |> check (W.rect W.caretTag x y w h)
let caretOf actor x y = area actor x y 1 pitch
let caret x y = caretOf app x y
let fieldOf actor kind (text:string) =
    for b in System.Text.Encoding.UTF8.GetBytes text do
        actor (W.textByte kind (int b)) |> check W.idle
let field kind text = fieldOf app kind text
let start width height =
    let actor = Actor.create ()
    actor (W.bindText false) |> check W.idle
    actor (W.configure 1) |> check W.idle
    actor (W.geometry width height 1) |> check W.redraw
    actor (W.focus 1) |> check W.redraw
    actor
let ink = 0
let underline = 0x285b90
let width (s:string) = s |> Seq.sumBy (int >> UiTextMetrics.advance)
let run x y rgb (s:string) =
    let mutable left = x
    [for ch in s do
        yield left, y, int ch, rgb
        left <- left + UiTextMetrics.advance (int ch)]

// The client supplies positions and scalars, not raster data. Reject any
// legacy bitmap text, and check every emitted rectangle against the surface.
let capture width height actor =
    let fills = ResizeArray<int * int * int * int * int>()
    let glyphs = ResizeArray<int * int * int * int>()
    let mutable color = 0
    let mutable word = actor W.beginFrame
    check W.damageTag (W.tag word)
    while word <> W.submit do
        word <- actor W.next
        let tag = W.tag word
        if tag = W.brushTag then color <- int word &&& 0xffffff
        elif tag = W.fillTag || tag = W.clipTag then
            let x, y, w, h = W.x word, W.y word, W.width word, W.height word
            check true (x + w <= width && y + h <= height)
            if tag = W.fillTag then fills.Add((x, y, w, h, color))
        elif tag = W.textGlyphTag then
            glyphs.Add((W.first word, W.second word, int word &&& 0xffffff, color))
        elif word <> W.submit then failwithf "unexpected %x" word
    actor (W.released true) |> check W.idle
    List.ofSeq glyphs, List.ofSeq fills
let frame () = capture 160 120 app
let pixel x y fills =
    let _, _, _, _, color =
        fills |> List.findBack (fun (l,t,w,h,_) -> x >= l && x < l+w && y >= t && y < t+h)
    color
let drawnCaret x y fills = check ink (pixel x y fills)
let underlined x y w fills =
    check true (List.contains (x, y + pitch - 2, w, 1, underline) fills)

let popupOf (items:string[]) count selected reading maxWidth maxHeight =
    let fills = ResizeArray<int * int * int * int>()
    let glyphs = ResizeArray<int * int * int * int>()
    let struct (w, h) =
        Candidate.draw items count selected reading maxWidth maxHeight
            (fun x y w h _ -> fills.Add((x, y, w, h)))
            (fun x y cp rgb -> glyphs.Add((x, y, cp, rgb)))
    check true (w > 0 && w <= maxWidth && h > 0 && h <= maxHeight)
    check true (fills.Count > 0 && glyphs.Count > 0)
    for x, y, fw, fh in fills do
        check true (x >= 0 && y >= 0 && fw > 0 && fh > 0 && x + fw <= w && y + fh <= h)
    for x, y, cp, _ in glyphs do
        check true (x >= 0 && y >= 0 && x + UiTextMetrics.advance cp <= w && y + 16 <= h)
    List.ofSeq glyphs
let popup (items:string[]) selected reading = popupOf items items.Length selected reading 1280 600
let rowOf cp glyphs =
    let _, row, _, _ = glyphs |> List.find (fun (_, _, scalar, _) -> scalar = cp)
    glyphs |> List.filter (fun (_, y, _, _) -> y = row)
let checkRun text glyphs =
    let x, y, _, rgb = List.head glyphs
    check (run x y rgb text) glyphs

let denied = Actor.create ()
check W.idle (denied (W.bind false))
check W.fault (denied W.textDone)
send (W.bindText false) W.idle
send W.textTarget W.textInactive
send (W.configure 1) W.idle
send (W.geometry 160 120 1) W.redraw
send (W.focus 1) W.redraw
caret origin origin
let empty, initial = frame ()
check [] empty
check 0xd9d9d9 (pixel 0 0 initial)
check ink (pixel Write.Margin Write.Margin initial)
check 0xffffff (pixel 80 60 initial)
drawnCaret origin origin initial
send (W.key 30 1 0) W.fault
send (W.textByte 2 65) W.fault
// The low 32 bits of a snapshot's last word are reserved.
for reserved in [1L; 3L; 5L; 0x80000000L; 0xffffffffL] do
    send (W.textDone ||| reserved) W.fault
field 0 "nihao"
send W.textDone W.redraw
// The popup anchors to the preedit's start; the caret is drawn at its end.
area app origin origin (width "nihao") pitch
let composing, composingFills = frame ()
check (run origin origin ink "nihao") composing
drawnCaret (origin + width "nihao") origin composingFills
underlined origin origin (width "nihao") composingFills
// Only the provider paints the popup, never the app's backing buffer.
for y = origin + pitch to 120 - origin - 1 do
    for x = origin to 160 - origin - 1 do check 0xffffff (pixel x y composingFills)
let chinese = popup [| "你号"; "你好" |] 1 "nihao"
rowOf (int '好') chinese |> List.tail |> checkRun "你好"
let sentence = String.replicate 4 "私は日本語を勉強しています"
let japanese = popup [| sentence |] 0 "watashiha"
rowOf (int '私') japanese |> List.tail |> checkRun sentence
let narrow = popupOf [| "日本語WiЖ" |] 1 0 "nihongo" 110 180
check true (narrow |> List.exists (fun (_, _, cp, _) -> cp = int 'Ж'))
// The counter spans the whole list, not the page or the unused backing slots.
let backing = Array.init 16 (fun i -> if i = 9 then "好" elif i < 11 then "你" else "私")
let paged = popupOf backing 11 9 "nihao" 640 300
check true (paged |> List.exists (fun (_, _, cp, _) -> cp = int '好'))
check false (paged |> List.exists (fun (_, _, cp, _) -> cp = int '私'))
rowOf (int '/') paged |> List.skip 5 |> checkRun "10 / 11"
field 1 "你好"
send W.textDone W.redraw
caret (origin + width "你好") origin
let committed, committedFills = frame ()
check (run origin origin ink "你好") committed
check false (committedFills |> List.exists (fun (_, _, _, _, color) -> color = underline))
send (W.edit W.editLeft) W.redraw
send (W.edit 8) W.redraw
caret origin origin
check (run origin origin ink "好") (fst (frame ()))
field 1 "𠮷"
send W.textDone W.redraw
caret (origin + UiTextMetrics.advance 0x20bb7) origin
check (origin,origin,0x20bb7,ink) (List.head (fst (frame ())))
send (W.edit 8) W.redraw
caret origin origin
send (W.edit 13) W.redraw
let row2 = origin + pitch
caret origin row2
field 0 "にほん"
send W.textDone W.redraw
area app origin row2 (width "にほん") pitch
drawnCaret (origin + width "にほん") row2 (snd (frame ()))
field 1 "日本"
send (W.focus 0) W.redraw
send W.textTarget W.textInactive
send W.textDone W.fault
send (W.edit W.editTab) W.fault
let blurred, blurredFills = frame ()
check 0xd9d9d9 (pixel Write.Margin Write.Margin blurredFills)
check 0xffffff (pixel origin row2 blurredFills)
check (run origin row2 ink "好") blurred
send (W.focus 1) W.redraw
send W.textDone W.redraw
caret origin row2
let press x y =
    let moved = app (W.pointer x y 0)
    if moved <> W.idle then check W.redraw moved
    send (W.button 0x110 1) W.redraw
let release () = send (W.button 0x110 0) W.redraw
let click x y = press x y; release ()
send (W.edit W.editTab) W.redraw
send W.textTarget W.textInactive
send (W.edit 8) W.fault
click 100 100
check true (app W.textTarget <> W.textInactive)
click origin (row2 + 5)
caret origin row2
send (W.edit W.editTab) W.redraw
send W.textTarget W.textInactive
send (W.edit W.editTab) W.redraw
caret origin row2
field 1 "привет"
send W.textDone W.redraw
caret (origin + width "привет") row2
click (origin + width "пр" + 1) (row2 + 5)
caret (origin + width "пр") row2
// Drag across two proportional glyphs. A preedit replaces the selection
// only visually; revocation must restore both text and selection.
press origin (row2 + 5)
send (W.pointer (origin + width "пр") (row2 + 5) 1) W.redraw
release ()
let selection = origin, row2, width "пр", pitch, 0xc3c3c3
check true (List.contains selection (snd (frame ())))
field 0 "に"
send W.textDone W.redraw
check (run origin row2 ink "にивет好") (fst (frame ()))
send (W.focus 0) W.redraw
send (W.textByte 1 65) W.fault
send (W.focus 1) W.redraw
let restored, restoredFills = frame ()
check (run origin row2 ink "привет好") restored
check true (List.contains selection restoredFills)
// So must an empty snapshot, without a blur.
field 0 "に"
send W.textDone W.redraw
check (run origin row2 ink "にивет好") (fst (frame ()))
send W.textDone W.redraw
let cancelled, cancelledFills = frame ()
check restored cancelled
check true (List.contains selection cancelledFills)
field 1 "Пр"
send W.textDone W.redraw
check (run origin row2 ink "Привет好") (fst (frame ()))
send (W.textByte 1 0xe3) W.idle
send W.textDone W.fault
send W.disconnected W.stop
send W.textDone W.stop

// Two roots share neither the draft nor the text session. Clicking the
// margin of one revokes its in-flight commit without disturbing the other.
let left = start 300 120
let right = start 300 120
fieldOf left 0 "にほん"
left W.textDone |> check W.redraw
fieldOf left 1 "日本"
fieldOf right 1 "Привет"
right W.textDone |> check W.redraw
left (W.pointer 2 2 0) |> check W.redraw
left (W.button 0x110 1) |> check W.redraw
left (W.button 0x110 0) |> check W.redraw
left W.textTarget |> check W.textInactive
left W.textDone |> check W.fault
caretOf right (origin + width "Привет") origin
check (run origin origin ink "Привет") (fst (capture 300 120 right))
left (W.edit W.editTab) |> check W.redraw
left W.textDone |> check W.redraw
caretOf left origin origin
check [] (fst (capture 300 120 left))

// One glyph fits on the first line; the remaining two wrap.
let wrapping = start 160 120
let lastCell = origin + 7 * 16
fieldOf wrapping 1 "日本日本日本日"
wrapping W.textDone |> check W.redraw
caretOf wrapping lastCell origin
fieldOf wrapping 0 "にほん"
wrapping W.textDone |> check W.redraw
area wrapping lastCell origin 16 (2 * pitch)
let _, wrappedFills = capture 160 120 wrapping
underlined lastCell origin 16 wrappedFills
underlined origin row2 32 wrappedFills
drawnCaret (origin + 32) row2 wrappedFills

// Filling the last cell exactly must not wrap the caret or a preedit's end.
let exactWidth = origin * 2 + 8 * 16
let exact = start exactWidth 120
fieldOf exact 1 "日本日本日本日本"
exact W.textDone |> check W.redraw
caretOf exact (lastCell + 16) origin
exact (W.edit W.editLeft) |> check W.redraw
fieldOf exact 0 "に"
exact W.textDone |> check W.redraw
area exact lastCell origin 16 pitch
let exactGlyphs, exactFills = capture exactWidth 120 exact
// Tk's inner border clips the right half of a two-pixel end caret.
drawnCaret (lastCell + 15) origin exactFills
check (origin, row2, int '本', ink) (List.last exactGlyphs)

// Window size changes the number of lines, never the font or its spacing.
let greeting = "Привет, мир! Wi日本"
check true (width "i" < width "W" && width "и" < width "日")
for w, h in [300,120; 760,420] do
    let actor = start w h
    fieldOf actor 1 greeting
    actor W.textDone |> check W.redraw
    caretOf actor (origin + width greeting) origin
    let glyphs, fills = capture w h actor
    check (run origin origin ink greeting) glyphs
    drawnCaret (origin + width greeting) origin fills
let tall = start 760 420
fieldOf tall 1 (String.replicate 15 "日\n" + "本")
tall W.textDone |> check W.redraw
caretOf tall (origin + 16) (origin + 15 * pitch)
let page, _ = capture 760 420 tall
check (origin, origin, int '日', ink) (List.head page)
check (origin, origin + 15 * pitch, int '本', ink) (List.last page)
printfn "native write: proportional Unicode, candidate layout, wrapped preedit, editing and revocation PASS"
