/// Authority is chosen at wiring time. It is never decoded from a client message.
module Presentation

[<RequireQualifiedAccess>]
type Grant =
    | Window
    | WindowFactory
    | Framebuffer
    | Demo
    | Display

// Bounded by the number of distinct surfaces the connection can stage.
[<Literal>]
let factoryCapacity = 4

let canCreate grant typed live =
    match grant with
    | Grant.Window -> typed && live = 0
    | Grant.WindowFactory -> typed && live < factoryCapacity
    | Grant.Framebuffer | Grant.Demo -> not typed && live = 0
    | Grant.Display -> false

let hasEvents grant =
    match grant with
    | Grant.Window | Grant.WindowFactory -> true
    | _ -> false

// A frame is a complete image. Empty damage means repaint the entire image.
// Divide before multiplying: extents and pitch can be supplied by another process.
let fits bytes stride w h =
    w > 0 && h > 0 && stride > 0 && (stride &&& 3) = 0 && w <= stride / 4 && stride <= bytes / h

let damageFits w h x y dw dh =
    (x = 0 && y = 0 && dw = 0 && dh = 0) ||
    (x >= 0 && y >= 0 && dw > 0 && dh > 0 && dw <= w - x && dh <= h - y)
