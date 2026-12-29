#load "compositor_fixture.fsx"

open DrawWire

let check label expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" label expected actual

let project draw slot x y w h pw ph flags =
    for op, value in [X,x; Y,y; Width,w; Height,h; BackedWidth,pw; BackedHeight,ph; Flags,flags] do
        draw (request op slot value) |> ignore

let paint draw layers stack l t r b =
    for op, value in [Left,l; Top,t; Right,r; Bottom,b] do draw (request op 0 value) |> ignore
    // Rebuild the requested stack through the same scene port as a host.
    let mutable visible = 0
    for rank = 7 downto 0 do
        let sid = ((stack >>> (4 * rank)) &&& 15) - 1
        if sid >= 0 then
            visible <- visible ||| (1 <<< sid)
            draw (CompositWire.request CompositWire.Map sid 0) |> ignore
    let mode = if layers &&& Background = 0 then layers ||| Preserve else layers &&& ~~~Background
    draw (CompositWire.request CompositWire.Paint (255 - visible) mode) |> ignore
    let mutable command = draw (request Next 0 0)
    [ while command <> 0L do
        let origin = draw (request Origin 0 0)
        let finish = draw (request End 0 0)
        yield opcode command, index command, (int origin, high origin, int finish, high finish)
        command <- draw (request Next 0 0) ]

let outer = Actor.create ()
let inner = Actor.create ()
let all = Background ||| Alpha ||| Panel ||| Pointer
let empty = 0,0,0,0
project outer 0 -5 3 20 12 10 6 (Window ||| Decorated)
project outer 7 0 0 100 100 100 100 0
project inner 0 2 1 4 4 0 0 Window
check "back to front and clipped exposed strips"
    [ Clear,0,empty; Copy,7,(1,4,11,13); Matte,0,(5,4,11,9); Matte,0,(1,9,11,13)
      Copy,0,(1,4,5,9); Chrome,0,empty; Overlay,0,empty; Cursor,0,empty ]
    (paint outer all 0x81 1 4 11 13)
check "unbacked child, no parent grants" [Matte,0,(2,1,6,5)] (paint inner 0 1 0 0 30 30)
check "opaque GT pass excludes translucent layers" [Copy,0,(0,3,5,9)]
    (paint outer Pointer 1 0 3 5 9)
check "shadow outside client" [Chrome,0,empty] (paint outer Alpha 1 15 1 20 5)
check "empty damage" [] (paint outer all 0x81 0 0 0 5)
check "hosted shell owns overlay and suppresses hidden cursor"
    [ThemeClear,0,empty; ShellBlit,0,empty]
    (paint outer (all ||| ShellLayer ||| PointerHidden) 0 0 0 1 1)
project outer 7 0 0 100 100 100 100 (Opaque ||| Decorated)
check "opaque cover stops ordinary alpha" [Copy,7,(0,0,2,2); Chrome,7,empty]
    (paint outer (Background ||| Alpha) 0x18 0 0 2 2)
check "reservation keeps all visible shadows, skips shell and client pixels"
    [Chrome,0,empty; Chrome,7,empty; Cursor,0,empty]
    (paint outer (Background ||| Pointer ||| ShellLayer ||| Reservations) 0x18 0 0 2 2)
check "hidden surfaces and pointer never reserve" []
    (paint outer (Pointer ||| PointerHidden ||| Reservations) 0 0 0 2 2)
project outer 0 65540 7 2 2 8 9 0
check "recycled slot and full coordinate width" [Copy,0,(65540,7,65542,9)]
    (paint outer 0 1 65536 0 65550 20)
for sid = 0 to 7 do project inner sid 0 0 9 9 4 4 (Window ||| Decorated)
let full = paint inner all 0x87654321 0 0 9 9
check "full program" 35 full.Length
check "eighth slot first" (Matte,7,(4,0,9,4)) full.[1]
check "last instruction" (Cursor,0,empty) full.[34]

let call actor op flags value = actor (request op flags value)
let effect actor op flags = call actor op flags 0
for actor in [outer; inner] do
    actor (CompositWire.request CompositWire.RequestFrame 0 0) |> ignore
    check "full redraw supersedes damage" 0L (effect actor Invalidate Hosted)
    check "flush consumes redraw" PaintNow (effect actor StartFlush 0)
    check "no second redraw" 0L (effect actor StartFlush 0)
    for op, value in [Left,12; Top,7; Right,30; Bottom,18; InsetLeft,2; InsetTop,4; InsetBorder,3] do
        call actor op 0 value |> ignore
call inner Margin 0 6 |> ignore
call inner Margin 0 2 |> ignore
check "previous active shadow retained" (pair 4 39) (call inner ClipX Framed 40)
check "shadow clipped to output" (pair 0 22) (call inner ClipY Framed 22)
check "no shadow for raw damage" (pair 12 30) (call inner ClipX 0 40)
check "margin isolated between outputs" (pair 9 34) (call outer ClipX Framed 40)
check "fully offscreen" 0L (call inner ClipX 0 10)
check "defer only on scanout" Queue (effect outer Invalidate CanQueue)
check "lost GT before first submit repaints queued damage" Repair (effect outer Scanout 0)
check "software capture uses canonical pixels" 0L (effect outer Readback 0)
check "nested damage sent upstream" PaintParent (effect inner Invalidate (Hosted ||| CanQueue))
check "clean parent" 0L (effect inner Submit Hosted)
check "parent ready" PresentParent (effect inner Submit (Dirty ||| Hosted))
inner (CompositWire.request FrameWire.Notify 0 FrameWire.Blocked) |> ignore
check "blocked parent retains damage" 0L (effect inner Submit (Dirty ||| Hosted))
check "independent scanout" PresentDisplay (effect outer Submit Dirty)
inner (CompositWire.request FrameWire.Notify 1 FrameWire.Writable) |> ignore
check "retry writable parent" PresentParent (call inner Submit (Dirty ||| Hosted) 1)
check "no blend hardware" Split (effect outer Scanout CanQueue)
check "blend hardware" Render (effect outer Scanout (CanQueue ||| CanBlend))
check "full page still verifies upload" (Upload ||| Compare) (effect outer CompletePass (PageFull ||| Verify))
check "GT capture redraws without consuming repair" Snapshot (effect outer Readback 0)
check "failed submission repairs shadow" Repair (effect outer Scanout 0)
check "later software submissions do not repaint" 0L (effect outer Scanout 0)

// Exhaustively compare the hardware pass with a pixel mask. Deliberately
// run a nested regular paint between pulls, as the real host does.
let partition (boxes: (int * int * int * int) list) =
    let call op slot value = inner (request op slot value)
    for op, value in [Left,0; Top,0; Right,33; Bottom,32] do call op 0 value |> ignore
    call Partition boxes.Length 0 |> ignore
    boxes |> List.iteri (fun i (x,y,r,b) ->
        [x;y;r;b] |> List.iteri (fun axis n -> call Reserve (i*4+axis) n |> ignore))
    let coverage = Array2D.zeroCreate<int> 33 32
    let mutable start = call OpaqueOrigin 0 0
    while start <> -1L do
        let finish = call OpaqueEnd 0 0
        let x,y,r,b = int start,high start,int finish,high finish
        paint inner 0 1 x y r b |> ignore
        for i = x to r-1 do
            for j = y to b-1 do coverage.[i,j] <- coverage.[i,j] + 1
        start <- call OpaqueOrigin 0 0
    for i = 0 to 32 do
        for j = 0 to 31 do
            let reserved = boxes |> List.exists (fun (x,y,r,b) -> x <= i && i < r && y <= j && j < b)
            check "each non-alpha pixel drawn exactly once" (if reserved then 0 else 1) coverage.[i,j]

partition []
partition [0,0,33,32]
partition [0,0,6,8; 2,2,9,12; 1,1,3,3; 32,3,40,40]
partition [for i = 0 to 15 do yield 2*i, i, 2*i+1, 32-i]
printfn "PASS: separate draw lists, resize, clipping, layers, opaque partition and command capacity"
