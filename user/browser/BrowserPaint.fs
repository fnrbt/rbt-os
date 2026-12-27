module BrowserPaint

// Browser.VmWire.writeDrawOps: little-endian list count, then tagged ops.
// Only solid fills in integer device pixels are accepted. Decode the entire
// list into a staging scene before touching any buffer or the profile.
let width = 320
let height = 200

open Rbt.Stdlib
open Rbt.Renderer

let private maxOps = 256

type Display = private {
    Buffers: RectScene.Scene[]
    mutable Visible: int
    mutable Staging: RectScene.Scene
}

let create slotCount =
    { Buffers = Array.init slotCount (fun _ -> RectScene.create maxOps)
      Visible = 0; Staging = RectScene.create maxOps }


// Decode exact integral binary64 values without a floating-point runtime.
// The accepted magnitude is below 2^16; all other encodings return 65536.
let private pixel data i =
    let bits = BitConverter.ToUInt64(data, i)
    let exponent = int ((bits >>> 52) &&& 2047UL) - 1023
    if bits <<< 1 = 0UL then 0
    elif exponent < 0 || exponent > 15 then 65536
    else
        let significand = (bits &&& 0xFFFFFFFFFFFFFUL) ||| 0x10000000000000UL
        let shift = 52 - exponent
        let n = significand >>> shift
        if n <<< shift <> significand then 65536
        elif bits >>> 63 <> 0UL then -(int n) else int n

// Wire bytes are straight RGBA. Premultiply once per color, not per pixel.
let private premultiply rgba =
    let a = rgba >>> 24
    let channel shift = (((rgba >>> shift) &&& 255u) * a + 127u) / 255u
    (a <<< 24) ||| (channel 0 <<< 16) ||| (channel 8 <<< 8) ||| channel 16

// Both the native document worker and the serial producer prefix VmWire
// with a 24-bit payload length and one byte of profile state.
let frameSize data = 4 + (BitConverter.ToInt32(data, 0) &&& 0xFFFFFF)

let private decode scene (data: byte[]) size =
    RectScene.clear scene
    let count =
        if size < 8 || size > data.Length || frameSize data <> size then -1
        else BitConverter.ToInt32(data, 4)
    let mutable pos = 8
    let mutable color = 0u
    let mutable hasColor = false
    let mutable valid = count >= 0 && count <= maxOps
    let mutable i = 0
    while valid && i < count do
        if pos >= size then valid <- false
        elif data.[pos] = 7uy && size - pos >= 5 then
            color <- premultiply (BitConverter.ToUInt32(data, pos+1))
            hasColor <- true
            pos <- pos + 5
        elif data.[pos] = 17uy && size - pos >= 33 && hasColor then
            let x = pixel data (pos+1)
            let y = pixel data (pos+9)
            let w = pixel data (pos+17)
            let h = pixel data (pos+25)
            valid <- x < 65536 && y < 65536 && w >= 0 && w < 65536 && h >= 0 && h < 65536
            if valid then
                let struct (x, y, w, h) = Composit.ScenePolicy.clip 0 0 width height x y w h
                RectScene.add scene x y w h color
            pos <- pos + 33
        else valid <- false
        i <- i + 1
    valid && pos = size

// Each scene follows its pixels through the buffer rotation. A display
// list matching the visible frame needs no grant; a list matching only the
// older back buffer needs a present but no pixel writes.
let private commit display persist present =
    let next = display.Staging
    let visible = display.Buffers.[display.Visible]
    let damage = RectScene.damage width height visible next
    let struct (_, _, w, _) = damage
    if w = 0 then persist ()
    else
        let mutable target = -1
        let accepted = present damage (fun slot fill ->
            target <- slot
            RectScene.repaint width height 0xFFFFFFFFu display.Buffers.[slot] next fill
            persist ())
        if accepted then
            display.Staging <- display.Buffers.[target]
            display.Buffers.[target] <- next
            display.Visible <- target
        accepted

let update display data size persist present =
    decode display.Staging data size && commit display persist present

