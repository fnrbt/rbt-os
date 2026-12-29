/// Each display has its own grab and restore history. Never integrate a drag
/// against the last frame: coalesced motion must keep the opposite edge fixed.
module WindowManager

open CompositWire

let private axis current start origin extent edges limited inset available limit =
    let delta = current - start
    if edges = 0 then DrawWire.pair (origin + delta) extent
    else
        let room = if edges &&& 1 <> 0 then origin + extent - inset else inset + available - origin
        let maximum = if limited then min limit room else room
        // ResizeGeometry uses bit 2 for left, bit 3 for right.
        let struct (x, _, width, _) =
            Composit.ResizeGeometry.resize (uint32 edges <<< 2) origin 0 extent MinContent
                delta 0 MinContent MinContent maximum MinContent
        DrawWire.pair x width

module Server = Composit.Desktop.Server

type private Placement =
    { Input: int[]
      History: int64[]
      mutable Left: int
      mutable Top: int
      mutable Width: int
      mutable Height: int
      mutable Origin: int64
      mutable Size: int64
      mutable WideFirst: bool
      mutable PrimaryPending: bool }

let private result p status x y w h =
    p.Origin <- DrawWire.pair x y
    p.Size <- DrawWire.pair w h
    int64 status

let private fit origin extent size hint = max origin (min hint (origin + extent - size))

let private place p status x y w h =
    result p status (fit p.Left p.Width w x) (fit p.Top p.Height h y) w h

let private remember p slot x y w h =
    p.History.[slot * 2] <- DrawWire.pair x w
    p.History.[slot * 2 + 1] <- DrawWire.pair y h

[<Literal>]
let private wideOffset = 1040 - 544
let private compact facts w h = facts &&& Framed <> 0 && w = 320 && h = 200

let private opening p drawing parent facts maxW maxH =
    let f = p.Input
    let w = f.[HintWidth]
    let h = f.[HintHeight]
    let framed = facts &&& Framed <> 0
    let lane = facts &&& (Absolute ||| ShellPlacement ||| Desktop) = Desktop
    p.PrimaryPending <- lane && f.[LaneX] = 0 && framed
    if w < MinContent || h < MinContent || w > maxW || h > maxH ||
       p.Width < MinContent || p.Height < MinContent then -1L
    elif w > p.Width || h > p.Height then
        // A scanout-sized guest may start without a frame on a small host.
        if framed && w = f.[ScreenWidth] && h = f.[ScreenHeight] && facts &&& Marked = 0 then
            result p 1 0 0 w h
        else -1L
    else
        let struct (x, y) =
            if parent >= 0 then
                let struct (px, py, _, _) = DrawProgram.geometry drawing parent
                struct (px + f.[HintX], py + f.[HintY])
            elif facts &&& ShellPlacement <> 0 then struct (f.[LaneX], f.[LaneY])
            elif facts &&& Absolute <> 0 || not framed then struct (f.[HintX], f.[HintY])
            else struct (f.[HintX] + f.[LaneX], f.[HintY] + f.[LaneY])
        let shift = lane && p.WideFirst && f.[LaneX] > 0 && compact facts w h
        place p 0 (if shift then x + wideOffset else x) y w h

let private plan p drawing slot facts =
    let action = facts &&& 15
    let full = (facts >>> 4) &&& 3
    let f = p.Input
    let limited = facts &&& Negotiated <> 0
    // Bound the negotiated content, not its movement across a large display.
    let maxW = if limited then min p.Width MaxContentWidth else p.Width
    let maxH = if limited then min p.Height MaxContentHeight else p.Height
    let sw = if limited then min f.[ScreenWidth] MaxContentWidth else f.[ScreenWidth]
    let sh = if limited then min f.[ScreenHeight] MaxContentHeight else f.[ScreenHeight]
    if action = Open then opening p drawing slot facts sw sh
    else
        let struct (x, y, w, h) = DrawProgram.geometry drawing slot
        match action with
        | Move when full = 0 -> place p MoveOnly f.[HintX] f.[HintY] w h
        | Sibling when full = 0 && f.[LaneX] > 0 && compact facts w h ->
            // Do not move a compact sibling after the user repositioned it.
            let hx = 96 + f.[LaneX]
            let hy = 96 + f.[LaneY]
            if x = fit p.Left p.Width w hx && y = fit p.Top p.Height h hy then
                place p MoveOnly (hx + wideOffset) hy w h
            else -1L
        | Resize when full = 0 ->
            let nw = f.[HintWidth]
            let nh = f.[HintHeight]
            if nw < MinContent || nh < MinContent || nw > maxW || nh > maxH then -1L
            else place p 0 x y nw nh
        | Reflow ->
            if full = 1 && sw = f.[ScreenWidth] && sh = f.[ScreenHeight] then result p 1 0 0 sw sh
            elif full <> 0 then result p 2 p.Left p.Top maxW maxH
            elif w <= maxW && h <= maxH then place p MoveOnly x y w h
            else place p 0 x y (min w maxW) (min h maxH)
        | SnapMaximize | Toggle when full = 0 ->
            remember p slot x y w h
            if facts &&& (Desktop ||| Framed) = (Desktop ||| Framed) || facts &&& Marked <> 0 then
                result p (EndDrag ||| 2) p.Left p.Top maxW maxH
            else result p (EndDrag ||| 1) 0 0 sw sh
        | SnapRestore | Toggle when full <> 0 ->
            let a = p.History.[slot * 2]
            let b = p.History.[slot * 2 + 1]
            let ow = DrawWire.high a
            let oh = DrawWire.high b
            // A guest opened fullscreen has no prior windowed bounds.
            place p EndDrag (int a) (int b) (if ow <= 0 then maxW else min ow maxW)
                                             (if oh <= 0 then maxH else min oh maxH)
        | SnapLeft | SnapRight | SnapTop | SnapBottom ->
            let tile =
                match action with
                | SnapLeft -> Server.Left
                | SnapRight -> Server.Right
                | SnapTop -> Server.Top
                | _ -> Server.Bottom
            let struct (nx, ny, nw, nh, _) = Server.tileBounds tile p.Left p.Top p.Width p.Height
            if nw < MinContent || nh < MinContent then -1L
            else
                if full = 0 then remember p slot x y w h
                result p 2 nx ny nw nh
        | _ -> -1L

let create capacity drawing (position: unit -> int64) =
    let p =
        { Input = Array.zeroCreate<int> PlanOrigin; History = Array.zeroCreate<int64> (2 * capacity)
          Left = 0; Top = 0; Width = 0; Height = 0; Origin = 0L; Size = 0L
          WideFirst = false; PrimaryPending = false }
    let mutable grab = -1
    let mutable mode = 0
    let mutable pointer = 0L
    let mutable left = 0
    let mutable top = 0
    let mutable width = 0
    let mutable height = 0
    // Work and drag origins occupy the signed 24-bit field. Extents
    // retain all 32 bits in arg. Other operations use extra as flags.
    let origin extra = (extra <<< 8) >>> 8
    let dispatch op arg extra =
        match op with
        | DragX | DragY when grab >= 0 ->
            let now = position ()
            let limited = mode &&& 16 <> 0
            let edges = mode &&& 15
            if op = DragX then
                if edges <> 0 && edges &&& 12 = 0 then DrawWire.pair left width
                else axis (int now) (int pointer) left width (edges >>> 2) limited (origin extra) arg MaxContentWidth
            elif edges <> 0 && edges &&& 3 = 0 then DrawWire.pair top height
            else axis (int (now >>> 32)) (int (pointer >>> 32)) top height (edges &&& 3) limited (origin extra) arg MaxContentHeight
        | WorkX -> p.Left <- origin extra; p.Width <- arg; 0L
        | WorkY -> p.Top <- origin extra; p.Height <- arg; 0L
        | WindowField when extra = PlanOrigin -> p.Origin
        | WindowField when extra = PlanSize -> p.Size
        | WindowField when extra < PlanOrigin -> p.Input.[extra] <- arg; 0L
        | WindowPlan when arg < capacity && (arg >= 0 || (arg = -1 && extra &&& 15 = Open)) ->
            plan p drawing arg extra
        | WindowOpened ->
            // Commit launch history only after the host obtains a surface.
            if not p.PrimaryPending then 0L
            else
                p.PrimaryPending <- false
                p.WideFirst <- p.Input.[HintWidth] >= 800
                if p.WideFirst then 1L else 0L
        | _ when arg < 0 || arg >= capacity -> -1L
        | BeginDrag ->
            let struct (x, y, w, h) = DrawProgram.geometry drawing arg
            grab <- arg
            pointer <- position ()
            mode <- extra
            left <- x
            top <- y
            width <- w
            height <- h
            0L
        | Remove ->
            if grab = arg then grab <- -1
            remember p arg 0 0 0 0
            0L
        | _ -> -1L
    dispatch
