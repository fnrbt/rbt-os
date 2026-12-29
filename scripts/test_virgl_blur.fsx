// Check RenderStream's Backdrop blur through Render/1 and libvirglrenderer.so.1, no EFI or KVM.
// VirglHost.fsx lists the assemblies to build first.
// EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 dotnet fsi --exec scripts/test_virgl_blur.fsx
#load "VirglHost.fsx"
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

let width, height = 13, 7
/// The blur rounds down exactly. Only blending the child may round differently.
let tolerance = 1

// --- CPU oracle, on premultiplied 0xAARRGGBB ----------------------------------

let channel (pixel: uint32) c = int (pixel >>> (8*c)) &&& 255
let pack value = Seq.fold (fun pixel c -> pixel ||| (uint32 (value c: int) <<< (8*c))) 0u [0..3]

/// Average 2*radius+1 pixels along (dx, dy), repeating the target's edges.
let average radius dx dy (pixels: uint32[]) =
    Array.init pixels.Length (fun i ->
        let at k =
            let x = Math.Clamp(i % width + k*dx, 0, width-1)
            let y = Math.Clamp(i / width + k*dy, 0, height-1)
            pixels.[y*width + x]
        pack (fun c -> List.sumBy (fun k -> channel (at k) c) [-radius..radius] / (2*radius + 1)))

let blur radius pixels =
    Seq.fold (fun pixels _ -> pixels |> average radius 1 0 |> average radius 0 1) pixels [1..3]

let over source target =
    pack (fun c -> channel source c + (channel target c * (255 - channel source 3) + 127) / 255)

let oracle (ops: Op[]) =
    let draw (pixels: uint32[]) op =
        let paint x0 y0 x1 y1 shade =
            pixels |> Array.mapi (fun i p ->
                let x, y = i % width, i / width
                if x >= x0 && x < x1 && y >= y0 && y < y1 then shade i p else p)
        match op with
        | Image (0,0,w,h,_,_,texels) when w = width && h = height -> paint 0 0 w h (fun i p -> over texels.[i] p)
        | PremulRect (x0,y0,x1,y1,argb) -> paint x0 y0 x1 y1 (fun _ p -> over argb p)
        | Backdrop (radius, [|x0;y0;x1;y1;255|]) ->
            let blurred = blur radius pixels
            paint x0 y0 x1 y1 (fun i _ -> blurred.[i])
        | _ -> failwithf "The oracle does not draw %A" op
    Array.fold draw (Array.zeroCreate<uint32> (width*height)) ops

/// The largest difference in any channel.
let distance a b =
    Array.map2 (fun p q -> Seq.max (Seq.map (fun c -> abs (channel p c - channel q c)) [0..3])) a b |> Array.max

// --- scenes -------------------------------------------------------------------

/// High contrast, without symmetry, and translucent, so that alpha is blurred too.
let background seed =
    let texels =
        Array.init (width*height) (fun i ->
            let x, y = i % width, i / width
            let value c = (x*x*29 + y*y*47 + x*y*13 + seed*61 + c*83) &&& 255
            let alpha = 128 + value 3 / 2
            pack (fun c -> if c = 3 then alpha else value c * alpha / 255))
    Image (0,0,width,height,width,height,texels)

/// A backdrop, its translucent child and an opaque overlay that covers part of the child.
let scene seed radius (x0, y0, x1, y1) =
    let back = background seed
    let filter = Backdrop (radius, [|x0;y0;x1;y1;255|])
    let child = PremulRect (5,2,10,6,0x80800000u)
    let overlay = PremulRect (8,1,11,4,0xff20c0f0u)
    let ops = [|back; filter; child; overlay|]
    // The pixels must be able to show a missing blur and either wrong order.
    for label, wrong in [ "no blur", [|back; child; overlay|]
                          "child blurred", [|back; child; filter; overlay|]
                          "overlay under child", [|back; filter; overlay; child|] ] do
        if distance (oracle ops) (oracle wrong) <= 16 then failwithf "Scene %d cannot detect: %s" seed label
    ops

// Two rounds of both regions, with new pixels and serials each time.
let frames =
    [ for round in 1..2 do
        sprintf "full region, round %d" round, scene (2*round) 2 (0,0,width,height)
        sprintf "limited region, round %d" round, scene (2*round + 1) 1 (3,1,9,5) ]

// --- one lane, opened as gpu-worker does --------------------------------------

/// Render every frame in one session. Returns the retained image of each.
let render () =
    // Readbacks are available, so an unwanted one would work and be recorded.
    let device = new VirglDevice(Gpu1Transport(submitImage, submit, releaseTexture))
    let exportImage (texture: GpuTexture) (descriptor: TextureDescriptor) (_: uint64) : Result<uint64, string> =
        try
            if descriptor.Format <> BGRA8Unorm || int descriptor.Width <> width || int descriptor.Height <> height then
                failwithf "Unexpected image: %A" descriptor
            Ok(uint64 (device.ExportImage texture))
        with e -> Error e.Message
    use session = new Service.Session(device, Some exportImage, maxLiveBytes = 268435456UL)
    let output =
        frames |> List.mapi (fun i (label, ops) ->
            let envelope = encodePremul (i+1) width height 0u ops
            if envelope.Length = 0 then failwithf "%s: could not encode" label
            match session.Submit(uint64 (i+1), envelope, envelope.Length) with
            | Ok(Service.Image ticket) -> label, images.[int ticket], oracle ops
            | Ok other -> failwithf "%s: expected a GPU image, got %A" label other
            | Error message -> failwithf "%s: %s" label message)
    if livePersistent () = 0 then failwith "Expected persistent textures in a live session"
    output

try
    withRenderer (fun () ->
        let output = render ()
        if livePersistent () <> 0 then failwithf "The session leaked %d persistent textures" (livePersistent ())
        if reads.Count <> 0 then failwithf "Rendering read back resources %A" (List.ofSeq reads)
        for label, id, expected in output do
            let bytes = Array.zeroCreate<byte> (width*height*4)
            transfer false 0 id width height bytes
            let pixels = Array.init expected.Length (fun i -> BitConverter.ToUInt32(bytes, 4*i))
            for i = 0 to pixels.Length - 1 do
                if distance [|pixels.[i]|] [|expected.[i]|] > tolerance then
                    failwithf "%s at (%d,%d): got %08x, expected %08x" label (i%width) (i/width) pixels.[i] expected.[i]
            printfn "PASS: %s" label
        if List.ofSeq reads <> List.map (fun (_, id, _) -> id) output then failwith "Expected one readback per image"
        printfn "PASS: no hidden readback, no persistent texture left")
finally callbacks.Free()
