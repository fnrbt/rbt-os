// Host only: run the browser's actual font store, HTML layout, paint and
// VmWire writer, then pass the resulting frame to both renderer builds.
module WebPaintWire

open System
open System.IO
open Browser
open Browser.DrawOp
open WebPaintChecks

let display = WebPaint.create ()
let encode write =
    use bytes = new MemoryStream()
    let writer = VmWire.createWriter 127 1048576 (fun data n -> bytes.Write(data, 0, n))
    write writer
    VmWire.flushWriter writer
    bytes.ToArray()

let query write =
    let request = encode write
    let reply = Array.zeroCreate<byte> 65536
    let call n = WebPaint.fontQuery display request n reply
    if call (request.Length - 1) <> -1 then failwith "accepted truncated font query"
    let n = call request.Length
    if n < 1 then failwithf "font query failed: %A" request
    let mutable pos = 0
    let take count =
        if count > n - pos then failwith "short font answer"
        let p = pos
        pos <- pos + count
        p
    let reader: VmWire.Reader =
        { Byte = fun () -> int reply.[take 1]
          Remaining = fun () -> n - pos
          ReadBytes = fun count -> Array.sub reply (take count) count }
    reader

let fonts = Fonts.create ()
Fonts.install fonts
let catalog = query (fun w -> w.Byte 21)
if catalog.Byte() <> 21 then failwith "font catalog"
Fonts.deliverCatalog fonts (Some (VmWire.readInt catalog))
let settle () =
    for batch in Fonts.pendingMatches fonts |> List.chunkBySize VmWire.maxFontMatchBatch do
        let answers = query (fun w ->
            w.Byte 19
            VmWire.writeInt w batch.Length
            for _, spec in batch do VmWire.writeString w spec)
        if answers.Byte() <> 19 || VmWire.readInt answers <> batch.Length then failwith "font matches"
        for key, _ in batch do
            let handle = VmWire.readInt answers
            let families = List.init (VmWire.readInt answers) (fun _ -> VmWire.readString answers)
            Fonts.deliverMatch fonts key (Fonts.makeSystemMatch (Some handle) families)
    for id in Fonts.pendingFaces fonts do
        let answer = query (fun w ->
            w.Byte 20
            VmWire.writeInt w id
            VmWire.writeInt w 0
            VmWire.writeInt w 4194304)
        if answer.Byte() <> 10 || VmWire.readInt answer <> 0 then failwith "font body header"
        let total = VmWire.readInt answer
        if total <> answer.Remaining() then failwith "font body length"
        Fonts.deliverFace fonts id (VmWire.readBytes answer total)

settle ()
for weight, strike in [400,display.Regular; 700,display.Bold] do
    let size = Rbt.Renderer.Text.unitsPerEm strike
    let sample = "Wieß"
    let shape () = Fonts.shapeForRendering ["sans-serif"] size weight false sample 0.0 0.0
    shape () |> ignore
    settle ()
    let run = shape () |> Option.get
    let expected = Rbt.Renderer.Text.measureWidth strike size sample
    if run.TotalAdvance <> expected || run.GlyphIds |> Array.exists ((=) 0us) then
        failwithf "Noto Sans %d: measured %g, expected %g; glyphs %A" weight run.TotalAdvance expected run.GlyphIds
    printfn "Noto Sans %d: %s = %g px at %g ppem" weight sample expected size

let resources = ResourceStore.create ()
ResourceStore.install resources
let photo = { W = 4; H = 2; Pixels = box 37 }
ResourceStore.deliverImage resources "picture.png" (ResourceStore.Decoded photo)
let html = """<!doctype html><style>
body{margin:0;font:20px sans-serif}div{position:absolute;left:20px;top:10px;width:260px;height:58px;
background:#ede9cc;border:4px solid #386315;color:#1937a1;border-radius:6px;padding:6px}
b{color:#a12217;font-weight:700}img{position:absolute;left:20px;top:100px;width:80px;height:40px}
</style><div>Page <b>Title</b></div><img src="picture.png">"""
let render () = StaticRender.render html 800.0 500.0
render () |> ignore
settle ()
let ops = render ()
let faces = ops |> List.choose (function DrawGlyphs(_,_,id,_,_,_,_) -> Some id | _ -> None) |> Set.ofList
if faces <> set [1;2] then failwithf "wrong glyph faces: %A" ops
let wire commands = encode (fun w -> VmWire.writeDrawOps w unbox<int> commands)
let frame = wire ops
let paint (data: byte[]) n = WebPaint.paint display data 0 n 0.0 0.0 resolve
if not (paint frame frame.Length) then failwithf "rejected HTML frame: %A" ops
let expected = fingerprint display
let fontHash = fontFingerprint display
let result = check frame expected fontHash
if result <> 42 then failwithf "HTML pixels: failure %d, ops: %A" result ops
let reject (data: byte[]) n =
    if paint data n then failwithf "accepted malformed list: %A" data
for n = 0 to frame.Length-1 do reject frame n
reject frame (frame.Length+1)
reject (Array.append frame [|0uy|]) (frame.Length+1)
for bad in [ [Restore]; [Save]; [Save;RestoreClip]; [FillRect(0.,0.,Double.NaN,2.)]
             [DrawGlyphs([|1us|],[||],1,16.,400,false,"")]; [SaveClipPath "M0 0Z1"; RestoreClip]
             [DrawImage(0.,0.,5.,5.,{ photo with W = 5 })]; [DrawImage(0.,0.,5.,5.,{ photo with Pixels = box 38 })] ] do
    let bytes = wire bad
    reject bytes bytes.Length
if fingerprint display <> expected then failwith "bad frame changed published pixels"
let crop = wire [Save; Translate(10.5, 2.); SaveClip(1.,1.,6.,7.); DrawImageRegion(0.,0.,9.,9.,2.,0.,2.,2.,photo); RestoreClip; Restore]
if not (paint crop crop.Length) || display.Frame.Px.[6*800+16] <> 0xff25a972u || display.Frame.Px.[6*800+19] <> 0xffffffffu then
    failwith "image crop, translated clip or reduced backing pixels"
let bytes = frame |> Array.map (fun b -> string b + "uy") |> String.concat ";"
System.IO.File.WriteAllText(Environment.GetCommandLineArgs().[1], $"module Probe\nlet main () = WebPaintChecks.check [|{bytes}|] {expected}u {fontHash}u\n")
printfn "HTML -> VmWire -> OS renderer: %d operations, %d bytes, frame %08x" ops.Length frame.Length expected
