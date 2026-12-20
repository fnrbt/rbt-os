// Exercise the native command stream with libvirglrenderer.so.1, no EFI or KVM.
// EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 dotnet fsi --exec scripts/test_virgl.fsx
#load "../os/font.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-renderer/Virgl.fs"

open System.Runtime.InteropServices
open Rbt.Renderer.Virgl
open Rbt.Renderer.PixelRaster

[<Literal>]
let lib = "libvirglrenderer.so.1"
[<DllImport(lib)>]
extern int virgl_renderer_init(nativeint cookie, int flags, nativeint callbacks)
[<DllImport(lib)>]
extern void virgl_renderer_cleanup(nativeint cookie)
[<DllImport(lib)>]
extern int virgl_renderer_context_create(int id, int length, string name)
[<DllImport(lib)>]
extern void virgl_renderer_context_destroy(int id)
[<DllImport(lib)>]
extern int virgl_renderer_resource_create(int[] args, nativeint iov, int count)
[<DllImport(lib)>]
extern void virgl_renderer_resource_unref(int id)
[<DllImport(lib)>]
extern void virgl_renderer_ctx_attach_resource(int ctx, int id)
[<DllImport(lib)>]
extern int virgl_renderer_submit_cmd(int[] words, int context, int length)
[<DllImport(lib)>]
extern int virgl_renderer_transfer_write_iov(int id, int ctx, int level, int stride, int layer, int[] box, int64 offset, nativeint[] iov, int count)
[<DllImport(lib)>]
extern int virgl_renderer_transfer_read_iov(int id, int ctx, int level, int stride, int layer, int[] box, int64 offset, nativeint[] iov, int count)

let check op status = if status <> 0 then failwithf "%s returned %d" op status
let transfer upload id w h (pixels: uint32[]) =
    let pin = GCHandle.Alloc(pixels, GCHandleType.Pinned)
    try
        let bytes = 4 * w * h
        let box = [| 0; 0; 0; w; h; 1 |]
        let iov = [| pin.AddrOfPinnedObject(); nativeint bytes |]
        if upload then
            virgl_renderer_transfer_write_iov(id, 1, 0, w*4, bytes, box, 0L, iov, 1) |> check "upload"
        else
            virgl_renderer_transfer_read_iov(id, 1, 0, w*4, bytes, box, 0L, iov, 1) |> check "readback"
    finally pin.Free()

let frame name clear (commands: Solid[]) (images: uint32[][]) =
    virgl_renderer_context_create(1, 3, "RBT") |> check "create context"
    let mutable last = 2
    let resource target format bind w h =
        let id = last + 1
        let args = [| id; target; format; bind; w; h; 1; 1; 0; 0; 0 |]
        virgl_renderer_resource_create(args, 0n, 0) |> check "create resource"
        last <- id
        virgl_renderer_ctx_attach_resource(1, id)
    try
        resource 2 1 0x40002 160 120
        resource 0 64 16 (commands.Length * 6 * 32) 1
        let reference = Array.create (160 * 120) (0xff000000u ||| uint32 clear)
        let mutable image = 0
        let mutable clip = 0, 0, 160, 120
        for command in commands do
            let l,t,r,b = clip
            let paint x0 y0 x1 y1 sample =
                for y = max t y0 to min b y1 - 1 do
                    for x = max l x0 to min r x1 - 1 do
                        let i = 160*y+x
                        reference.[i] <- blend (sample (x-x0) (y-y0)) reference.[i]
            let texture x0 y0 x1 y1 w h texels =
                resource 2 1 8 w h
                transfer true last w h texels
                let nearest p src dst = ((p*2+1) * src) / (dst*2)
                paint x0 y0 x1 y1 (fun x y -> texels.[nearest y h (y1-y0) * w + nearest x w (x1-x0)])
            match command with
            | SetClip (x0,y0,x1,y1) -> clip <- max 0 x0, max 0 y0, min 160 x1, min 120 y1
            | FillRect (x0,y0,x1,y1,rgb) -> paint x0 y0 x1 y1 (fun _ _ -> 0xff000000u ||| uint32 rgb)
            | Image (x0,y0,x1,y1,w,h) ->
                texture x0 y0 x1 y1 w h images.[image]
                image <- image + 1
            | Glyph (x0,y0,x1,y1,ch,rgb) ->
                let texels = Array.init 128 (fun n ->
                    if fontGlyphs.[ch*16+n/8] &&& (128 >>> (n%8)) = 0 then 0u else 0xff000000u ||| uint32 rgb)
                texture x0 y0 x1 y1 8 16 texels
            | Triangle _ -> failwith "triangle covered by the EFI probe"
        let stream = solidWords clear commands
        if stream.Length > (3584-32)/4 then failwith "oversized SUBMIT_3D"
        virgl_renderer_submit_cmd(stream, 1, stream.Length) |> check "submit"
        let pixels = Array.zeroCreate<uint32> reference.Length
        transfer false 3 160 120 pixels
        for i = 0 to pixels.Length - 1 do
            if pixels.[i] <> reference.[i] then
                failwithf "%s at (%d,%d): got %08x, expected %08x" name (i%160) (i/160) pixels.[i] reference.[i]
    finally
        virgl_renderer_context_destroy(1)
        for id = 3 to last do virgl_renderer_resource_unref(id)
    printfn "PASS: %s (%d resources)" name (last-2)

// EGL + surfaceless, callbacks v1. Readback is synchronous; no fence events.
let callbacks = GCHandle.Alloc([| 1n; 0n; 0n; 0n; 0n |], GCHandleType.Pinned)
try
    virgl_renderer_init(1n, 9, callbacks.AddrOfPinnedObject()) |> check "init"
    try
        let image w h = Array.init (w*h) (fun i ->
            if i % 5 = 0 then 0u elif i % 3 = 0 then 0x80302060u else 0xff000000u ||| uint32 (i*701))
        frame "clipped image and glyph" 0x14283c
            [| SetClip (12,18,136,98); FillRect (0,0,80,120,0x804020)
               Image (4,8,148,112,18,13); Glyph (48,20,96,116,82,0xfab512) |] [|image 18 13|]
        frame "full-frame image" 0x203060 [| Image (0,0,160,120,160,120) |] [|image 160 120|]
        frame "reused texture IDs and overlapping images" 0x203060
            [| Image (-2,-4,158,116,80,60); Image (40,20,128,84,11,8); Glyph (72,24,96,72,66,0x23efad) |]
            [|image 80 60; image 11 8|]
        frame "image to solid to image" 0x402010
            [| Image (5,6,65,36,5,3); FillRect (10,20,120,80,0xbb5522)
               SetClip (8,12,144,100); Image (6,4,150,112,9,9) |] [|image 5 3; image 9 9|]
        frame "solid-only reuse" 0x204080
            [| FillRect (6,4,150,112,0x55ae3f); SetClip (180,0,190,100); FillRect (0,0,160,120,0xff0000) |] [||]
    finally virgl_renderer_cleanup(1n)
finally callbacks.Free()
