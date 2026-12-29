module DrawClient

open DrawWire

let call desktop op flags value =
    CompositImage.invoke desktop (request op flags value)

let private send desktop op slot value =
    call desktop op slot value |> ignore

let margin desktop pixels = send desktop Margin 0 pixels

let insets desktop left top border =
    send desktop InsetLeft 0 left
    send desktop InsetTop 0 top
    send desktop InsetBorder 0 border

let clip desktop flags width height x y r b =
    SceneClient.damage desktop x y r b
    let horizontal = call desktop ClipX flags width
    let vertical = call desktop ClipY flags height
    let l = int horizontal
    let t = int vertical
    let right = high horizontal
    let bottom = high vertical
    if l < 0 || t < 0 || right > width || bottom > height || l > right || t > bottom then
        failwith "damage outside target"
    struct (l, t, right, bottom)

let next desktop = CompositImage.invoke desktop (request Next 0 0)

// A live but hidden surface is not a grant for the current damage pass.
let grantedSlots (plan: int64) =
    let mutable bits = 0
    let mutable order = plan &&& 0xffffffffL
    while order <> 0L do
        let sid = (int order &&& 15) - 1
        if sid >= 0 && sid < CompositWire.capacity then bits <- bits ||| (1 <<< sid)
        order <- order >>> 4
    bits

// The desktop never owns the backing grant. Its proposed subrectangle must
// be inside both the damage and the actual grant before any byte offset is
// formed. Width/height for a copy are the retained frame, not the request.
let rectangle desktop bx by br bb x y w h =
    let origin = CompositImage.invoke desktop (request Origin 0 0)
    let finish = CompositImage.invoke desktop (request End 0 0)
    let l = int origin
    let t = high origin
    let r = int finish
    let b = high finish
    if l < bx || t < by || r > br || b > bb || l >= r || t >= b ||
       l < x || t < y || r > x + w || b > y + h then failwith "draw outside grant"
    struct (l, t, r, b)

let opaque desktop boxes x0 y0 x1 y1 paint =
    let count = gpuRegionCount boxes
    if count = 0 then paint x0 y0 x1 y1
    else
        SceneClient.damage desktop x0 y0 x1 y1
        send desktop Partition count 0
        for i = 0 to count - 1 do
            let struct (l, t, r, b) = gpuRegionBox boxes i
            let k = i * 4
            send desktop Reserve k l
            send desktop Reserve (k + 1) t
            send desktop Reserve (k + 2) r
            send desktop Reserve (k + 3) b
        let mutable origin = CompositImage.invoke desktop (request OpaqueOrigin 0 0)
        while origin <> -1L do
            let finish = CompositImage.invoke desktop (request OpaqueEnd 0 0)
            let l = int origin
            let t = high origin
            let r = int finish
            let b = high finish
            if l < x0 || t < y0 || r > x1 || b > y1 || l >= r || t >= b then
                failwith "draw outside damage"
            paint l t r b
            origin <- CompositImage.invoke desktop (request OpaqueOrigin 0 0)
