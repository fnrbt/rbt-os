// Exercise RenderStream through Render/1 and libvirglrenderer.so.1, no EFI or KVM.
// VirglHost.fsx lists the assemblies to build first.
// EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 dotnet fsi --exec scripts/test_virgl.fsx
#load "VirglHost.fsx"
#load "../lib/graphics/font.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-renderer/RenderStream.fs"

open System
open Rbt.Gpu.Device
open Rbt.Gpu.Render
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1
open Rbt.Renderer
open Rbt.Renderer.RenderStream
open VirglHost

// Rbt.Gpu.Device.CullMode.None shadows Option.None: always qualify it.

/// A retained GPU image and the pixels it must hold, as 0xAARRGGBB.
type Rendered = { Label: string; Ticket: int; Width: int; Height: int; SwapRedBlue: bool; Expected: uint32[] }

/// Read a retained image, bypassing Render/1, and compare every pixel.
let verify (image: Rendered) =
    let bytes = Array.zeroCreate<byte> (image.Width * image.Height * 4)
    transfer false 0 images.[image.Ticket] image.Width image.Height bytes
    let pixels =
        Array.init image.Expected.Length (fun i ->
            let p = BitConverter.ToUInt32(bytes, 4*i)
            if image.SwapRedBlue then (p &&& 0xff00ff00u) ||| ((p >>> 16) &&& 0xffu) ||| ((p &&& 0xffu) <<< 16) else p)
    for i = 0 to pixels.Length - 1 do
        if pixels.[i] <> image.Expected.[i] then
            failwithf "%s at (%d,%d): got %08x, expected %08x" image.Label (i%image.Width) (i/image.Width) pixels.[i] image.Expected.[i]
    pixels

/// Render.maxEnvelope in user/render.fs: what one lane submission can carry.
let maxEnvelope = 0x1000000

/// One Render/1 session, opened as gpu-worker does for each lane. The driver lets
/// a session hold 8 images, so no test here makes more than that in one.
type Lane() =
    let device = new VirglDevice(Gpu1Transport(submitImage, submit, releaseTexture))
    let mutable serial = 0
    let mutable exported = 0
    let mutable presented : TextureDescriptor option = Option.None
    let exportImage (texture: GpuTexture) (descriptor: TextureDescriptor) (_: uint64) : Result<uint64, string> =
        try
            if exported = 8 then failwith "This session already holds 8 images"
            let ticket = device.ExportImage texture
            exported <- exported + 1
            presented <- Some descriptor
            Ok(uint64 ticket)
        with e -> Error e.Message
    let session = new Service.Session(device, Some exportImage)

    /// Submit the frame that `build` makes for the next serial.
    let submitNext (label: string) (build: int -> byte[]) =
        serial <- serial + 1
        presented <- Option.None
        let envelope = build serial
        if envelope.Length = 0 then failwithf "%s: could not encode frame %d" label serial
        if envelope.Length > maxEnvelope then failwithf "%s: envelope of %d bytes" label envelope.Length
        session.Submit(uint64 serial, envelope, envelope.Length)

    /// Submit a readback frame, and return its pixels as 0xAARRGGBB.
    member _.Readback(label: string, width: int, height: int, build: int -> byte[]) : uint32[] =
        match submitNext label build with
        | Ok(Service.Bytes bytes) ->
            if presented.IsSome then failwithf "%s: a readback also presented an image" label
            if bytes.Length <> width*height*4 then failwithf "%s: got %d bytes for %dx%d" label bytes.Length width height
            Array.init (width*height) (fun i -> BitConverter.ToUInt32(bytes, 4*i))
        | Ok output -> failwithf "%s: expected a readback, got %A" label output
        | Error message -> failwithf "%s: %s" label message

    /// Submit a presenting frame. Its output must be a new GPU image of the given
    /// size, which outlives this session.
    member _.Render(label: string, width: int, height: int, expected: uint32[], build: int -> byte[]) : Rendered =
        match submitNext label build with
        | Ok(Service.Image ticket) ->
            if not (images.ContainsKey(int ticket)) then failwithf "%s: ticket %d has no GPU texture" label ticket
            let descriptor = presented.Value
            if int descriptor.Width <> width || int descriptor.Height <> height then
                failwithf "%s: presented %dx%d, expected %dx%d" label descriptor.Width descriptor.Height width height
            let swap =
                match descriptor.Format with
                | BGRA8Unorm -> false
                | RGBA8Unorm -> true
                | format -> failwithf "%s: unexpected image format %A" label format
            { Label = label; Ticket = int ticket; Width = width; Height = height; SwapRedBlue = swap; Expected = expected }
        | Ok output -> failwithf "%s: expected a GPU image, got %A" label output
        | Error message -> failwithf "%s: %s" label message

    interface IDisposable with
        member _.Dispose() = (session :> IDisposable).Dispose()

/// The CPU reference: clear, then clip, scale and blend each operation in order.
let reference width height clear (ops: Op[]) =
    let pixels = Array.create (width * height) (0xff000000u ||| uint32 clear)
    let mutable clip = 0, 0, width, height
    for op in ops do
        let l,t,r,b = clip
        let paint x0 y0 x1 y1 sample =
            for y = max t y0 to min b y1 - 1 do
                for x = max l x0 to min r x1 - 1 do
                    let i = width*y+x
                    pixels.[i] <- PixelRaster.blend (sample (x-x0) (y-y0)) pixels.[i]
        match op with
        | SetClip (x0,y0,x1,y1) -> clip <- (max 0 x0, max 0 y0, min width x1, min height y1)
        | FillRect (x0,y0,x1,y1,rgb) -> paint x0 y0 x1 y1 (fun _ _ -> 0xff000000u ||| uint32 rgb)
        | Image (x0,y0,x1,y1,w,h,texels) ->
            let nearest p src dst = ((p*2+1) * src) / (dst*2)
            paint x0 y0 x1 y1 (fun x y -> texels.[nearest y h (y1-y0) * w + nearest x w (x1-x0)])
        | Triangle _ | PremulRect _ | PremulTriangle _ | Sample _ | Fragment _ | Backdrop _ ->
            failwithf "The CPU reference does not draw %A" op
    pixels

/// Every image so far, to be checked again after later work and disposal.
let rendered = ResizeArray<Rendered>()

/// Render, compare and return the pixels read back from the GPU.
let run (lane: Lane) label width height expected build =
    let image = lane.Render(label, width, height, expected, build)
    let pixels = verify image
    rendered.Add image
    printfn "PASS: %s" label
    pixels

let frame lane label width height clear (ops: Op[]) =
    run lane label width height (reference width height clear ops) (fun serial -> RenderStream.encode serial width height clear ops)

let image w h = Array.init (w*h) (fun i ->
    if i % 5 = 0 then 0u elif i % 3 = 0 then 0x80302060u else 0xff000000u ||| uint32 (i*701))
let picture x0 y0 x1 y1 w h = Image (x0,y0,x1,y1,w,h,image w h)
let glyph x0 y0 x1 y1 ch rgb =
    let texels = Array.init 128 (fun n ->
        if Font.fontGlyphs.[ch*16+n/8] &&& (128 >>> (n%8)) = 0 then 0u else 0xff000000u ||| uint32 rgb)
    Image (x0,y0,x1,y1,8,16,texels)

/// The part of a window at (x,y) inside a half-open clip, as a scene rectangle.
let visible width height x y (l,t,r,b) =
    let x0, y0 = max x l, max y t
    let x1, y1 = min (x+width) r, min (y+height) b
    if x1 <= x0 || y1 <= y0 then failwith "Expected a visible window"
    [| x0-x; y0-y; x0; y0; x1-x0; y1-y0 |]

/// Compose app over desktop, showing only the given rectangles of the app.
let compose lane label (width, height, desktop: uint32[]) (appWidth, appHeight, app: uint32[]) (rects: int[]) =
    // The top byte of XRGB is undefined, so make it vary: the output must be opaque.
    let undefinedAlpha = Array.mapi (fun i p -> (p &&& 0x00ffffffu) ||| (uint32 ((i*37) &&& 255) <<< 24))
    let expected = desktop |> Array.map (fun p -> p ||| 0xff000000u)
    for rect in Array.chunkBySize 6 rects do
        let sx, sy, dx, dy, w, h = rect.[0], rect.[1], rect.[2], rect.[3], rect.[4], rect.[5]
        for y = 0 to h-1 do
            for x = 0 to w-1 do
                expected.[(dy+y)*width+dx+x] <- app.[(sy+y)*appWidth+sx+x] ||| 0xff000000u
    let raw (pixels: uint32[]) =
        let bytes = Array.zeroCreate<byte> (pixels.Length*4)
        Buffer.BlockCopy(undefinedAlpha pixels, 0, bytes, 0, bytes.Length)
        bytes
    run lane label width height expected (fun serial ->
        let struct (prefix, baseOffset, appOffset) = RenderStream.scene serial width height appWidth appHeight rects
        if baseOffset <> prefix.Length || appOffset <> baseOffset + width*height*4 then
            failwithf "%s: invalid offsets %d and %d after a %d-byte prefix" label baseOffset appOffset prefix.Length
        Array.concat [ prefix; raw desktop; raw app ])

/// The five command-stream cases, as consecutive frames of one session.
let commandStream lane =
    let frame label clear ops = frame lane label 160 120 clear ops |> ignore
    frame "clipped image and glyph" 0x14283c
        [| SetClip (12,18,136,98); FillRect (0,0,80,120,0x804020)
           picture 4 8 148 112 18 13; glyph 48 20 96 116 82 0xfab512 |]
    frame "full-frame image" 0x203060 [| picture 0 0 160 120 160 120 |]
    frame "reused session and overlapping images" 0x203060
        [| picture (-2) (-4) 158 116 80 60; picture 40 20 128 84 11 8; glyph 72 24 96 72 66 0x23efad |]
    frame "image to solid to image" 0x402010
        [| picture 5 6 65 36 5 3; FillRect (10,20,120,80,0xbb5522)
           SetClip (8,12,144,100); picture 6 4 150 112 9 9 |]
    frame "solid-only reuse" 0x204080
        [| FillRect (6,4,150,112,0x55ae3f); SetClip (180,0,190,100); FillRect (0,0,160,120,0xff0000) |]

/// Read a frame back explicitly. It must match the same reference exactly.
let readback (lane: Lane) label width height clear ops =
    let expected = reference width height clear ops
    let pixels = lane.Readback(label, width, height, fun serial -> RenderStream.encodeReadback serial width height clear ops)
    for i = 0 to pixels.Length - 1 do
        if pixels.[i] <> expected.[i] then
            failwithf "%s at (%d,%d): got %08x, expected %08x" label (i%width) (i/width) pixels.[i] expected.[i]
    printfn "PASS: %s" label

/// Explicit readbacks between presenting frames of the same session, which must
/// leave the lane usable. The wide one exceeds the 4 MiB of a vertex buffer.
let explicitReadback (lane: Lane) =
    let width, height, clear = 160, 120, 0x304050
    let ops = [| SetClip (4,6,150,110); picture 0 0 160 120 19 11; FillRect (30,20,90,70,0x9030c0); glyph 60 24 108 120 82 0xfab512 |]
    readback lane "explicit readback" width height clear ops
    readback lane "explicit 2688x960 readback" 2688 960 0x182838
        [| FillRect (0,0,1345,481,0x904020); picture 1025 1 1092 46 67 45
           SetClip (3,5,2687,959); FillRect (2601,901,2688,960,0x20a060); picture 2625 917 2688 960 63 43 |]
    frame lane "image after readback" width height clear ops |> ignore

/// An app in a desktop, itself a window of another desktop. Clients and compositor
/// have separate live sessions on one renderer, and every layer's pixels are the
/// GPU's own output from the layer below.
let nestedComposition client compositor =
    let app =
        frame client "nested app" 40 30 0x702030
            [| SetClip (3,2,37,27); picture 0 0 40 30 13 7; FillRect (20,10,60,20,0x30c060); glyph 5 4 21 28 65 0xf0e020 |]
    let innerDesktop =
        frame client "nested inner desktop" 96 72 0x105070 [| picture 0 0 96 72 17 11; FillRect (0,0,96,6,0xd0d0d0) |]
    let outerDesktop =
        frame client "nested outer desktop" 160 120 0x503010 [| picture 0 0 160 120 23 19; FillRect (0,112,160,120,0x2040a0) |]
    // The app hangs off the left and bottom edges.
    let inner =
        compose compositor "nested inner composition" (96, 72, innerDesktop) (40, 30, app)
            (visible 40 30 (-7) 50 (0,0,96,72))
    // The inner desktop hangs off the top and right edges, and something in the
    // outer desktop covers part of it, leaving two visible rectangles. The second
    // reaches the inner desktop's last row.
    let window = visible 96 72 90 (-9)
    compose compositor "nested outer composition" (160, 120, outerDesktop) (96, 72, inner)
        (Array.append (window (0,0,120,40)) (window (128,0,160,120)))
    |> ignore

/// Pixels in which any shift, also by a multiple of 256, or another seed shows.
let pattern seed w h =
    Array.init (w*h) (fun i ->
        let x, y = i % w, i / w
        let channel value shift = uint32 (value &&& 255) <<< shift
        channel (x*7 + seed*53) 0 ||| channel (y*5 + seed*29) 8 ||| channel ((x ^^^ y) + (x >>> 8)*31 + (y >>> 8)*97 + seed*17) 16)

/// Two 1280x800 guests take turns in live sessions of their own, then a 2688x960
/// host shows the last screen of each. Every screen has new pixels, and closing one
/// session must change neither its images nor the other session.
let wideScenes () =
    let width, height = 1280, 800
    let appWidth, appHeight = 1021, 767
    if GpuRenderSeam.renderSceneBytes width height appWidth appHeight = 0 then failwith "The guest frame exceeds the wire limit"
    // The window crosses some edges of the screen, and a strip covers part of it.
    let guest lane name seed x y =
        let window = visible appWidth appHeight x y
        compose lane (sprintf "%s screen %d" name seed) (width, height, pattern seed width height)
            (appWidth, appHeight, pattern (seed + 100) appWidth appHeight)
            (Array.append (window (0,0,width,333)) (window (0,350,width,height)))
    let verifyFirst () =
        let images = rendered.FindAll(fun image -> image.Label.StartsWith "wide guest A")
        if images.Count <> 3 then failwithf "Expected 3 images of the first guest, got %d" images.Count
        for image in images do verify image |> ignore
    use second = new Lane()
    let left =
        use first = new Lane()
        guest first "wide guest A" 1 (-13) 41 |> ignore
        guest second "wide guest B" 2 300 (-7) |> ignore
        guest first "wide guest A" 3 300 41 |> ignore
        guest second "wide guest B" 4 (-13) (-7) |> ignore
        guest first "wide guest A" 5 (-13) (-7)
    verifyFirst ()
    let right = guest second "wide guest B" 6 300 41
    verifyFirst ()
    printfn "PASS: closed guest's images unchanged while the other renders"
    let hostWidth, hostHeight = 2688, 960
    use host = new Lane()
    let window x y = visible width height x y (0,0,hostWidth,hostHeight)
    let desktop =
        compose host "wide host with one guest" (hostWidth, hostHeight, pattern 7 hostWidth hostHeight) (width, height, left) (window 32 80)
    compose host "wide host with both guests" (hostWidth, hostHeight, desktop) (width, height, right) (window 1417 177) |> ignore

try
    withRenderer (fun () ->
        let stream () =
            use client = new Lane()
            commandStream client
            explicitReadback client
        let nested () =
            use client = new Lane()
            use compositor = new Lane()
            nestedComposition client compositor
        stream ()
        nested ()
        wideScenes ()
        // Later frames, and disposing the sessions, must not have changed any image.
        for image in rendered do verify image |> ignore
        printfn "PASS: %d images unchanged after session disposal" rendered.Count)
finally callbacks.Free()
