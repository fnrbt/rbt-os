module DrawProgram

open DrawWire

// A surface contributes at most two unbacked strips, one copy and one
// decoration. Reuse a fixed command buffer across all damage and GT passes.
type Program = private {
    Fields: int[]
    Damage: int[]
    Commands: int64[]
    mutable Count: int
    mutable Read: int
}

let private emit p op slot x0 y0 x1 y1 =
    let i = p.Count
    let rgb =
        match op with
        | Clear -> 0x1E2430L
        | Matte -> 0x11151DL
        | _ -> 0L
    p.Commands.[i] <- instruction op slot ||| rgb
    p.Commands.[i + 1] <- pair x0 y0
    p.Commands.[i + 2] <- pair x1 y1
    p.Count <- i + 3

let private clipped p op slot x0 y0 x1 y1 =
    let l = max x0 p.Damage.[0]
    let t = max y0 p.Damage.[1]
    let r = min x1 p.Damage.[2]
    let b = min y1 p.Damage.[3]
    if l < r && t < b then emit p op slot l t r b

let private surface p layers slot =
    let baseIndex = slot * 7 - 1
    let f = p.Fields
    let x = f.[baseIndex + X]
    let y = f.[baseIndex + Y]
    let w = f.[baseIndex + Width]
    let h = f.[baseIndex + Height]
    let right = x + min w f.[baseIndex + BackedWidth]
    let bottom = y + min h f.[baseIndex + BackedHeight]
    let flags = f.[baseIndex + Flags]
    if layers &&& Reservations = 0 then
        if flags &&& Window <> 0 then
            clipped p Matte slot right y (x + w) bottom
            clipped p Matte slot x bottom (x + w) (y + h)
        clipped p Copy slot x y right bottom
    // Shadows and title bars extend outside the client. The rasterizer
    // intersects their actual extents with the damage box.
    if layers &&& (Alpha ||| Reservations) <> 0 && flags &&& Decorated <> 0 then emit p Chrome slot 0 0 0 0

let private current p field =
    if p.Read < 0 || p.Read >= p.Count then 0L else p.Commands.[p.Read + field]

let geometry p slot =
    let i = slot * 7 - 1
    let f = p.Fields
    struct (f.[i + X], f.[i + Y], f.[i + Width], f.[i + Height])

let remove p slot =
    for field = 0 to 6 do p.Fields.[slot * 7 + field] <- 0

let covers p slot =
    let i = slot * 7 - 1
    let f = p.Fields
    let x = f.[i + X]
    let y = f.[i + Y]
    f.[i + Flags] &&& Opaque <> 0 && x <= p.Damage.[0] && y <= p.Damage.[1] &&
    x + min f.[i + Width] f.[i + BackedWidth] >= p.Damage.[2] &&
    y + min f.[i + Height] f.[i + BackedHeight] >= p.Damage.[3]

let paint p layers stack =
    p.Count <- 0
    p.Read <- -3
    if p.Damage.[0] < p.Damage.[2] && p.Damage.[1] < p.Damage.[3] then
        let reserve = layers &&& Reservations <> 0
        if not reserve && layers &&& Background <> 0 then
            let clear = if layers &&& (ApplicationDesktop ||| ShellLayer) <> 0 then ThemeClear else Clear
            emit p clear 0 0 0 0 0
        let mutable seen = 0
        for rank = CompositWire.capacity - 1 downto 0 do
            let slot = ((stack >>> (4 * rank)) &&& 15) - 1
            if slot >= 0 && slot < CompositWire.capacity && seen &&& (1 <<< slot) = 0 then
                seen <- seen ||| (1 <<< slot)
                surface p layers slot
        if not reserve then
            if layers &&& ShellLayer <> 0 then emit p ShellBlit 0 0 0 0 0
            elif layers &&& Panel <> 0 then emit p Overlay 0 0 0 0 0
        if (reserve || layers &&& Alpha <> 0) && layers &&& (Pointer ||| PointerHidden) = Pointer then
            emit p Cursor 0 0 0 0 0

// A depth-first subtraction has at most three deferred siblings per
// reservation. Do not coalesce output: even one pixel of a shadow must
// survive the subsequent hardware copy.
type private PartitionState = {
    mutable Reserved: int[]
    mutable Stack: int[]
    mutable Depth: int
    mutable Count: int
    mutable Finish: int64
}

let private push p first l t r b =
    if l < r && t < b then
        let i = p.Depth * 5
        p.Stack.[i] <- l
        p.Stack.[i + 1] <- t
        p.Stack.[i + 2] <- r
        p.Stack.[i + 3] <- b
        p.Stack.[i + 4] <- first
        p.Depth <- p.Depth + 1

let private partition p n (box: int[]) =
    p.Count <- n
    p.Depth <- 0
    if p.Reserved.Length < n * 4 then p.Reserved <- Array.zeroCreate (n * 4)
    let size = (3 * n + 1) * 5
    if p.Stack.Length < size then p.Stack <- Array.zeroCreate size
    push p 0 box.[0] box.[1] box.[2] box.[3]

let private opaque p =
    let mutable origin = -1L
    while origin = -1L && p.Depth > 0 do
        p.Depth <- p.Depth - 1
        let i = p.Depth * 5
        let x = p.Stack.[i]
        let y = p.Stack.[i + 1]
        let u = p.Stack.[i + 2]
        let v = p.Stack.[i + 3]
        let mutable j = p.Stack.[i + 4]
        let mutable split = false
        while not split && j < p.Count do
            let k = j * 4
            let l = max x p.Reserved.[k]
            let t = max y p.Reserved.[k + 1]
            let r = min u p.Reserved.[k + 2]
            let b = min v p.Reserved.[k + 3]
            j <- j + 1
            if l < r && t < b then
                split <- true
                push p j r t u b
                push p j x t l b
                push p j x b u v
                push p j x y u t
        if not split then
            origin <- pair x y
            p.Finish <- pair u v
    origin

// The same bounds calculation handles stale geometry and current slots.
// Keep the largest observed shadow so focus changes erase the old raster.
let private clip (box: int[]) axis extent before after =
    let l = max 0 (box.[axis] - before)
    let r = min extent (box.[axis + 2] + after)
    if l >= r then 0L else pair l r

let create (frame: Composit.Desktop.Server.Frame) output =
    let p = { Fields = Array.zeroCreate (7 * CompositWire.capacity); Damage = Array.zeroCreate 4
              Commands = Array.zeroCreate (3 * (4 * CompositWire.capacity + 3)); Count = 0; Read = 0 }
    let cuts = { Reserved = [||]; Stack = [||]; Count = 0; Depth = 0; Finish = 0L }
    // Queued damage can precede the first successful GT submission.
    // Losing offload in that interval also requires a full CPU repaint.
    let mutable staleShadow = false
    let mutable margin = 1
    let mutable left = 0
    let mutable top = 0
    let mutable border = 0
    let dispatch op slot value =
        if op >= X && op <= Flags && slot < CompositWire.capacity then
            p.Fields.[slot * 7 + op - 1] <- value
            0L
        elif op >= Left && op <= Bottom then
            p.Damage.[op - Left] <- value
            0L
        elif op = Next then
            if p.Read < p.Count then p.Read <- p.Read + 3
            current p 0
        elif op = Origin then current p 1
        elif op = End then current p 2
        elif op = Partition then
            partition cuts slot p.Damage
            0L
        elif op = Reserve && slot < cuts.Count * 4 then
            cuts.Reserved.[slot] <- value
            0L
        elif op = OpaqueOrigin then opaque cuts
        elif op = OpaqueEnd then cuts.Finish
        elif op = Margin then margin <- max margin value; 0L
        elif op = InsetLeft then left <- value; 0L
        elif op = InsetTop then top <- value; 0L
        elif op = InsetBorder then border <- value; 0L
        elif op = ClipX || op = ClipY then
            let axis = op - ClipX
            if slot &&& Framed = 0 then clip p.Damage axis value 0 0
            else clip p.Damage axis value ((if axis = 0 then left else top) + margin) (border + margin)
        elif op = Invalidate then
            if frame.Pending then 0L
            elif slot &&& Hosted <> 0 then PaintParent
            elif slot &&& CanQueue <> 0 then
                staleShadow <- true
                Queue
            else PaintNow
        elif op = StartFlush then
            if not frame.Pending then 0L
            else
                Composit.Desktop.Server.beginFrame frame
                PaintNow
        elif op = Submit then
            if slot &&& Dirty = 0 then 0L
            elif slot &&& Hosted = 0 then PresentDisplay
            elif FrameFlow.dispatch output FrameWire.Poll value 1 = 0L then PresentParent
            else 0L
        elif op = Scanout then
            if slot &&& CanQueue <> 0 then
                staleShadow <- true
                if slot &&& CanBlend <> 0 then Render else Split
            elif staleShadow then
                staleShadow <- false
                Repair
            else 0L
        elif op = CompletePass then
            (if slot &&& PageFull <> 0 then Upload else 0L) |||
            (if slot &&& Verify <> 0 then Compare else 0L)
        elif op = Readback then
            if staleShadow then Snapshot else 0L
        else -1L
    struct (p, dispatch)
