// Exercise RenderStream through Render/1 and libvirglrenderer.so.1, no EFI or KVM.
// VirglHost.fsx lists the assemblies to build first.
// EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 dotnet fsi --exec scripts/test_virgl.fsx
#load "VirglHost.fsx"
#load "../lib/graphics/font.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-gpu/src/Render/Portable.fs"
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

/// One Render/1 session, opened as gpu-worker does for each lane.
type Lane() =
    let device = new VirglDevice(Gpu1Transport(submitImage, releaseTexture))
    let mutable serial = 0UL
    let mutable presented : TextureDescriptor option = Option.None
    let exportImage (texture: GpuTexture) (descriptor: TextureDescriptor) (_: uint64) : Result<uint64, string> =
        try
            let ticket = device.ExportImage texture
            presented <- Some descriptor
            Ok(uint64 ticket)
        with e -> Error e.Message
    let session = new Service.Session(device, Some exportImage)

    /// Submit the frame that `build` makes for the next serial. Its output must be
    /// a new GPU image of the given size, which outlives this session.
    member _.Render(label: string, width: int, height: int, expected: uint32[], build: uint64 -> byte[]) : Rendered =
        serial <- serial + 1UL
        presented <- Option.None
        let envelope = build serial
        match session.Submit(serial, envelope, envelope.Length) with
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
        | Triangle _ -> failwith "triangle covered by the EFI probe"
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

try
    withRenderer (fun () ->
        let render () =
            use client = new Lane()
            use compositor = new Lane()
            commandStream client
            nestedComposition client compositor
        render ()
        // Later frames, and disposing the sessions, must not have changed any image.
        for image in rendered do verify image |> ignore
        printfn "PASS: %d images unchanged after session disposal" rendered.Count)
finally callbacks.Free()
