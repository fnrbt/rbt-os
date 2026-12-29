#load "../lib/protocols/GraphicsCaps.fs"
#load "../lib/protocols/WindowWire.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../lib/graphics/UiTextBlend.fs"
#load "../lib/graphics/Window.fs"
#load "../../rbt-wisp/Checkbox.fs"
#load "../user/boxes/Widget.fs"
#load "../user/apps/DepthWindow.fs"

open Window
module W = WindowWire

let check expected actual = if expected <> actual then failwithf "expected %A; got %A" expected actual
let configure step serial w h =
    step (W.configure serial) |> check W.idle
    step (W.geometry w h 1)

// Consume display commands into two persistent buffers, exactly one out of
// date. Validate against visible pixels, not just the application's model.
let render step (pixels: int[,]) =
    let damage = step W.beginFrame
    check W.damageTag (W.tag damage)
    let mutable color = 0
    let mutable command = step W.next
    while command <> W.submit do
        let kind = W.tag command
        if kind = W.brushTag then
            color <- int (Rbt.Renderer.PixelRaster.blend (uint32 (command >>> 24)) (uint32 command &&& 0xffffffu)) &&& 0xffffff
        elif kind = W.fillTag then
            for y = W.y command to W.y command + W.height command - 1 do
                for x = W.x command to W.x command + W.width command - 1 do pixels.[x,y] <- color
        elif kind = W.glyphTag then
            if int command &&& 127 <> 32 then pixels.[W.first command, W.second command] <- color
        elif kind <> W.clipTag then failwithf "bad draw command: %x" command
        command <- step W.next
    rect (W.x damage) (W.y damage) (W.width damage) (W.height damage)

let app = Actor.create ()
app (W.configure 1) |> check W.fault
app (W.bind false) |> check W.idle
app (W.bind true) |> check W.fault
let a = Array2D.create 160 120 -1
let b = Array2D.create 160 120 -1
let full = rect 0 0 160 120
configure app 1 160 120 |> check W.redraw
render app a |> check full
check 0xff0000 a.[70,40]
check 0x00ff00 a.[100,48]
check 0x2c2e34 a.[12,113]
check 0x102040 a.[148,108]
// Coalesce the pointer press and key while the first frame is in flight.
app (W.pointer 12 113 0) |> check W.idle
app (W.button 0x110 1) |> check W.idle
app (W.key 30 1 0) |> check W.idle
app W.beginFrame |> check W.fault
app (W.released true) |> check W.redraw
render app b |> check (rect 6 16 138 102)
check 0x7f4080 b.[32,32]
check 0x00bf80 b.[100,48]
check 0xf8fafd b.[15,109]
check 0x5c9ae8 b.[9,105]
check 0x102040 b.[159,119]
check 0xe4e6ea b.[66,102]
app (W.released true) |> check W.idle
app (W.focus 0) |> check W.idle
app (W.button 0x110 1) |> check W.idle
app (W.key 30 2 0) |> check W.idle
app (W.key 30 1 0) |> check W.redraw
// Only the caption changed relative to b, but a still needs the tinted scene.
render app a |> check (rect 26 102 96 16)
check 0x7f4080 a.[32,32]
check 0x102040 a.[66,102]
app (W.released true) |> check W.idle
app (W.key 57 1 0) |> check W.redraw
render app b |> check (rect 6 16 138 102)
check 0xff0000 b.[32,32]
check 0x2c2e34 b.[12,113]
// Superseded configure never publishes stale size, even if rejection and
// new configure arrive in reverse order. Disconnection terminates the loop.
configure app 3 180 144 |> check W.idle
configure app 2 42 12 |> check W.idle
app (W.released false) |> check W.redraw
let resized = Array2D.create 180 144 -1
render app resized |> check (rect 0 0 180 144)
check 0x2c2e34 resized.[12,137]
app W.disconnected |> check W.stop
app (W.released true) |> check W.stop

let mutable last = unchanged ()
let mutable released = -1
let custom =
    run (fun caps ->
        check true caps.Gpu.IsNone
        { Handle = fun _ event ->
              match event with
              | Pointer(x, y, buttons) -> last <- rect x y buttons 5; last
              | Released(serial, _) -> released <- serial; unchanged ()
              | _ -> unchanged ()
          Paint = fun config c ->
              Canvas.fill c config.Bounds 0
              let child = Canvas.clip (Canvas.translate c 3 2) (rect 1 1 2 2)
              Canvas.line child -1 2 5 2 0 0xffffff })
custom (W.bind false) |> check W.idle
configure custom 11 8 8 |> check W.redraw
let small = Array2D.create 8 8 -1
render custom small |> check (rect 0 0 8 8)
check 0xffffff small.[4,4]
check 0 small.[3,4]
check 0 small.[6,4]
custom (W.released true) |> check W.idle
check 11 released
custom (W.pointer -2 -3 7) |> check W.redraw
check (rect -2 -3 7 5) last
render custom small |> check (rect 0 0 5 2)
custom W.close |> check W.stop
// Distinct R/B channels, ignored X byte and a non-white destination.
for coverage = 0 to 255 do
    let channel fg bg = (fg * coverage + 127) / 255 + (bg * (255 - coverage) + 127) / 255
    let expected = (channel 252 19 <<< 16) ||| (channel 57 206 <<< 8) ||| channel 16 64
    check expected (UiTextBlend.blend 0xfc3910 0xa513ce40 coverage)

// Signed local origins survive translation. Invalid input must not spill
// into the coordinate bits, and off-screen origins must not wrap into view.
let glyphs =
    run (fun _ ->
        { Handle = fun _ _ -> unchanged ()
          Paint = fun _ c ->
              let child = Canvas.clip (Canvas.translate c 3 2) (rect -5 -4 7 7)
              for scalar in [0x20bb7; 0xd800; 0x110000; -1] do
                  Canvas.textGlyph child -6 -6 0x123456 scalar
              Canvas.textGlyph child 65536 0 0x123456 65 })
glyphs (W.bind false) |> check W.idle
configure glyphs 1 8 8 |> check W.redraw
glyphs W.beginFrame |> check (W.rect W.damageTag 0 0 8 8)
glyphs W.next |> check (W.rect W.clipTag 0 0 5 5)
glyphs W.next |> check (W.brush 0u 0x123456)
for expected in [0x20bb7; 0xfffd; 0xfffd; 0xfffd] do
    let word = glyphs W.next
    check W.textGlyphTag (W.tag word)
    check -3 (W.first word)
    check -4 (W.second word)
    check expected (int word &&& 0xffffff)
glyphs W.next |> check W.submit

let gpuApp =
    run (fun caps ->
        let gpu = Option.get caps.Gpu
        let fill = GraphicsCaps.Fill(1, 2, 6, 7, 0xff00)
        let triangle = GraphicsCaps.Triangle(1, 2, 3, 4, 5, 6, 0xff0000)
        check false (gpu.Present(0, [|fill|]))
        { Handle = fun _ event ->
              match event with
              | Key (1,1,_) -> caps.Window.Close()
              | Key _ -> caps.Window.Invalidate()
              | _ -> ()
              unchanged ()
          Paint = fun _ _ ->
              check false (gpu.Present(0, Array.create 4 triangle))
              check true (gpu.Present(0x123456, [|fill;triangle|]))
              check false (gpu.Present(0, [|fill|])) })
gpuApp (W.bind true) |> check W.idle
configure gpuApp 1 16 16 |> check W.redraw
gpuApp W.beginFrame |> check (W.rect W.damageTag 0 0 16 16)
for expected in [W.gpuFrame 0x123456 2; W.gpuFill 1 2 6 7; W.gpuEnd 0 0 0xff00;
                 W.gpuTriangle 1 2 3 4; W.gpuEnd 5 6 0xff0000; W.submit] do
    gpuApp W.next |> check expected
gpuApp (W.released true) |> check W.idle
gpuApp (W.key 57 1 0) |> check W.redraw
gpuApp (W.key 1 1 0) |> check W.stop
printfn "native window: input, damage, clipped paint, release and resize PASS"
