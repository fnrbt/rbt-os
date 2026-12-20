module WebPaintChecks

open Rbt.Renderer

// Same VmWire bytes and the same intrinsic-vs-backing image contract on
// .NET and rbtc. Compare the complete native content, not the op count.
let fingerprint (display: WebPaint.Display) =
    let mutable h = 2166136261u
    for px in display.Frame.Px do h <- (h ^^^ px) * 16777619u
    h

let image = Framebuffer.ofArray [|0xffb61964u; 0xff25a972u|] 2 1
let resolve id = if id = 37 then Some (4, 2, image) else None

let fontFingerprint display =
    let reply = Array.zeroCreate<byte> 65536
    let mutable hash = 2166136261u
    for id = 1 to 2 do
        let request = [|20uy;byte id;0uy;0uy;0uy;0uy;0uy;0uy;0uy;0uy;0uy;64uy;0uy|]
        let length = WebPaint.fontQuery display request request.Length reply
        for i = 0 to length-1 do hash <- (hash ^^^ uint32 reply.[i]) * 16777619u
    hash

let check (data: byte[]) expected fontHash =
    let display = WebPaint.create ()
    let pixels = display.Frame.Px
    let draw n = WebPaint.paint display data 0 n 0.0 0.0 resolve
    if fontFingerprint display <> fontHash then 9
    elif not (draw data.Length) then 1
    elif fingerprint display <> expected then 2
    elif draw (data.Length-1) || fingerprint display <> expected then 3
    else
        let mutable regular = 0
        let mutable bold = 0
        let mutable border = 0
        for px in pixels do
            if px = 0xff1937a1u then regular <- regular + 1
            if px = 0xffa12217u then bold <- bold + 1
            if px = 0xff386315u then border <- border + 1
        if regular < 30 || bold < 30 then 4
        elif border < 500 then 5
        elif pixels.[120*800 + 25] <> 0xffb61964u || pixels.[120*800 + 94] <> 0xff25a972u then 6
        elif not (WebPaint.paint display data 0 data.Length 0.0 90.0 resolve) then 7
        elif pixels.[30*800 + 25] <> 0xffb61964u || pixels.[30*800 + 94] <> 0xff25a972u then 8
        else 42
