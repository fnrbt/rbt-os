module VkDemo

// Offscreen Vulkan 1.0 renderer and entry point for the triangle demo and, with
// CUBE defined, vkcube. RBT_WINDOW also presents each verified frame. VkDevice and VkPipeline own every other Vulkan object;
// this module owns the command pool, command buffer and fence.
//
// Status codes (0 = success):
//    80 bad capture arguments    81 scratch allocation     82 command pool
//    83 command buffer           84 fence                  85 upload begin
//    86 upload end               87 upload submit          88 upload wait
//    89 upload fence reset       90 command buffer reset   91 render begin
//    92 render end               93 render submit          94 render wait
//    95 render fence reset       96 missing assets
//   100 clear pixels (both demos)
//   101 triangle center / cube coverage
//   102 triangle near top / cube texture variation
//   103 triangle far left
//   110 window present (RBT_WINDOW)
//   118 device wait idle        119 scratch release

open VkAbi

[<CompilerIntrinsic("nativeData:rbt_vk_assets")>]
let assetAddress () : int64 = failwith "intrinsic"

#if VK_CAPTURE
#else
[<CompilerIntrinsic("sysv:rbt_pal_alloc_pages")>]
let rbt_pal_alloc_pages (hint: int64) (pages: int64) (prot: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_free_pages")>]
let rbt_pal_free_pages (address: int64) (pages: int64) : int64 = failwith "intrinsic"
#endif

#if RBT_WINDOW
// Exports the image to the compositor through an SDK ticket; the image must be
// in TRANSFER_SRC_OPTIMAL. Zero means the compositor accepted the frame, not
// that it was displayed; there is no WSI swapchain or frame pacing.
[<CompilerIntrinsic("sysv-dynamic:rbt_window_present_vk_image")>]
let presentImage (device: int64) (image: int64) : int64 = failwith "intrinsic"
#endif

[<Literal>]
let ScratchBytes = 8192L

[<Literal>]
let FenceTimeoutNs = 5000000000L

#if CUBE
[<Literal>]
let FrameCount = 80L
#else
[<Literal>]
let FrameCount = 1L
#endif

// ---- Command objects ------------------------------------------------------
// Creates write to a temporary, so a failed call never leaves an undefined
// handle in a slot that cleanup would later destroy.

let createPool (s: int64) : int64 =
    let ci = info (s + 512L) 24L 39
    w32 (ci + 16L) 2 // RESET_COMMAND_BUFFER_BIT
    w32 (ci + 20L) (int (rd (s + Family)))
    let out = s + 576L
    wr out 0L
    let result = int (vkCreateCommandPool (rd (s + Device)) ci 0L out)
    if result = 0 then
        wr (s + Pool) (rd out)
        0L
    else
        82L

let createCommand (s: int64) : int64 =
    let ai = info (s + 512L) 32L 40
    wr (ai + 16L) (rd (s + Pool))
    w32 (ai + 24L) 0 // PRIMARY
    w32 (ai + 28L) 1
    let out = s + 576L
    wr out 0L
    let result = int (vkAllocateCommandBuffers (rd (s + Device)) ai out)
    if result = 0 then
        wr (s + Command) (rd out)
        0L
    else
        83L

let createFence (s: int64) : int64 =
    let ci = info (s + 512L) 24L 8
    let out = s + 576L
    wr out 0L
    let result = int (vkCreateFence (rd (s + Device)) ci 0L out)
    if result = 0 then
        wr (s + Fence) (rd out)
        0L
    else
        84L

// ---- Recording helpers ----------------------------------------------------

// Flags stay zero: the render commands are submitted once per frame.
let beginCommand (s: int64) : int =
    let bi = info (s + 512L) 32L 42
    int (vkBeginCommandBuffer (rd (s + Command)) bi)

// VkImageMemoryBarrier (72 bytes) for the single color mip and layer.
let imageBarrier (at: int64) (image: int64) (srcAccess: int) (dstAccess: int) (oldLayout: int) (newLayout: int) : int64 =
    let b = info at 72L 45
    w32 (b + 16L) srcAccess
    w32 (b + 20L) dstAccess
    w32 (b + 24L) oldLayout
    w32 (b + 28L) newLayout
    w32 (b + 32L) (-1) // QUEUE_FAMILY_IGNORED
    w32 (b + 36L) (-1)
    wr (b + 40L) image
    w32 (b + 48L) 1 // ASPECT_COLOR
    w32 (b + 56L) 1 // levelCount
    w32 (b + 64L) 1 // layerCount
    b

// VkBufferImageCopy (56 bytes): tightly packed, whole color image.
let imageCopy (at: int64) (width: int) (height: int) : int64 =
    zero at 56L
    w32 (at + 16L) 1 // ASPECT_COLOR
    w32 (at + 28L) 1 // layerCount
    w32 (at + 44L) width
    w32 (at + 48L) height
    w32 (at + 52L) 1
    at

// Returns code, code+1 or code+2 for submit, wait or fence-reset failure.
let submitAndWait (s: int64) (code: int64) : int64 =
    let si = info (s + 512L) 72L 4
    w32 (si + 40L) 1
    wr (si + 48L) (s + Command)
    let device = rd (s + Device)
    let mutable status = 0L
    if int (vkQueueSubmit (rd (s + Queue)) 1L si (rd (s + Fence))) <> 0 then
        status <- code
    // VK_TIMEOUT is positive, so any nonzero result is a failure.
    if status = 0L then
        if int (vkWaitForFences device 1L (s + Fence) 1L FenceTimeoutNs) <> 0 then
            status <- code + 1L
    if status = 0L then
        if int (vkResetFences device 1L (s + Fence)) <> 0 then
            status <- code + 2L
    status

// ---- Texture upload -------------------------------------------------------

#if CUBE
let recordUpload (s: int64) : unit =
    let cmd = rd (s + Command)
    let image = rd (s + Texture)
    // UNDEFINED -> TRANSFER_DST_OPTIMAL, TOP_OF_PIPE -> TRANSFER
    let toCopy = imageBarrier (s + 640L) image 0 0x1000 0 7
    vkCmdPipelineBarrier cmd 1L 0x1000L 0L 0L 0L 0L 0L 1L toCopy
    let region = imageCopy (s + 768L) 256 256
    vkCmdCopyBufferToImage cmd (rd (s + Auxiliary)) image 7L 1L region
    // TRANSFER_DST -> SHADER_READ_ONLY_OPTIMAL, TRANSFER -> FRAGMENT_SHADER
    let toSample = imageBarrier (s + 640L) image 0x1000 0x20 7 5
    vkCmdPipelineBarrier cmd 0x1000L 0x80L 0L 0L 0L 0L 0L 1L toSample

let uploadTexture (s: int64) : int64 =
    let mutable status = 0L
    if beginCommand s <> 0 then
        status <- 85L
    if status = 0L then
        recordUpload s
        if int (vkEndCommandBuffer (rd (s + Command))) <> 0 then
            status <- 86L
    if status = 0L then
        status <- submitAndWait s 87L
    if status = 0L then
        if int (vkResetCommandBuffer (rd (s + Command)) 0L) <> 0 then
            status <- 90L
    status
#endif

// ---- Render commands ------------------------------------------------------

// Two VkClearValue (16 bytes each), as IEEE-754 single bit patterns.
let writeClears (at: int64) : unit =
    zero at 32L
#if CUBE
    w32 at 0x3E4CCCCD // 0.2
    w32 (at + 4L) 0x3E4CCCCD
    w32 (at + 8L) 0x3E4CCCCD
#else
    w32 at 0x3D75C28F // 0.06
    w32 (at + 4L) 0x3DB851EC // 0.09
    w32 (at + 8L) 0x3E23D70A // 0.16
#endif
    w32 (at + 12L) 0x3F800000
    w32 (at + 16L) 0x3F800000 // depth 1.0, stencil 0

let recordDraws (s: int64) (cmd: int64) : unit =
#if CUBE
    vkCmdBindDescriptorSets cmd 0L (rd (s + Layout)) 0L 1L (s + DescriptorSet) 0L 0L
    vkCmdDraw cmd 36L 1L 0L 0L
#else
    let offset = s + 768L
    wr offset 0L
    vkCmdBindVertexBuffers cmd 0L 1L (s + Input) offset
    vkCmdBindIndexBuffer cmd (rd (s + Auxiliary)) 0L 0L // UINT16
    // Near then far; exercises firstIndex and signed vertexOffset separately.
    vkCmdDrawIndexed cmd 3L 1L 3L (-3L) 0L
    vkCmdDrawIndexed cmd 3L 1L 0L 3L 0L
#endif

let recordReadback (s: int64) (cmd: int64) : unit =
    let image = rd (s + Color)
    // COLOR_ATTACHMENT -> TRANSFER_SRC_OPTIMAL, COLOR_OUTPUT -> TRANSFER
    let toCopy = imageBarrier (s + 640L) image 0x100 0x800 2 6
    vkCmdPipelineBarrier cmd 0x400L 0x1000L 0L 0L 0L 0L 0L 1L toCopy
    let region = imageCopy (s + 768L) Width Height
    vkCmdCopyImageToBuffer cmd image 6L (rd (s + Readback)) 1L region
    // VkMemoryBarrier: TRANSFER_WRITE -> HOST_READ, TRANSFER -> HOST
    let toHost = info (s + 832L) 24L 46
    w32 (toHost + 16L) 0x1000
    w32 (toHost + 20L) 0x2000
    vkCmdPipelineBarrier cmd 0x1000L 0x4000L 0L 1L toHost 0L 0L 0L 0L

let recordRender (s: int64) : int64 =
    if beginCommand s <> 0 then
        91L
    else
        let cmd = rd (s + Command)
        let clears = s + 704L
        writeClears clears
        let rp = info (s + 640L) 64L 43
        wr (rp + 16L) (rd (s + Pass))
        wr (rp + 24L) (rd (s + Framebuffer))
        w32 (rp + 40L) Width // renderArea.extent; offset stays zero
        w32 (rp + 44L) Height
        w32 (rp + 48L) 2
        wr (rp + 56L) clears
        vkCmdBeginRenderPass cmd rp 0L
        vkCmdBindPipeline cmd 0L (rd (s + Pipeline))
        recordDraws s cmd
        vkCmdEndRenderPass cmd
        recordReadback s cmd
        if int (vkEndCommandBuffer cmd) <> 0 then 92L else 0L

// ---- Pixel verification ---------------------------------------------------
// Readback is BGRA8, so a little-endian pixel holds B in its low byte.

let pixelAt (s: int64) (x: int) (y: int) : int =
    rd32 (rd (s + ReadbackPtr) + (int64 y * int64 Width + int64 x) * 4L)

let difference (a: int) (b: int) : int =
    if a > b then a - b else b - a

// Largest per-channel RGB distance from the expected color.
let colorError (pixel: int) (r: int) (g: int) (b: int) : int =
    let dr = difference ((pixel >>> 16) &&& 255) r
    let dg = difference ((pixel >>> 8) &&& 255) g
    let db = difference (pixel &&& 255) b
    let drg = if dr > dg then dr else dg
    if drg > db then drg else db

#if CUBE
let countBits (value: int64) : int =
    let mutable rest = value
    let mutable count = 0
    while rest <> 0L do
        rest <- rest &&& (rest - 1L)
        count <- count + 1
    count

let verifyCorners (s: int64) : int64 =
    let right = Width - 1
    let bottom = Height - 1
    let mutable status = 0L
    if colorError (pixelAt s 0 0) 51 51 51 > 4 then status <- 100L
    if colorError (pixelAt s right 0) 51 51 51 > 4 then status <- 100L
    if colorError (pixelAt s 0 bottom) 51 51 51 > 4 then status <- 100L
    if colorError (pixelAt s right bottom) 51 51 51 > 4 then status <- 100L
    status

// Samples a 128x160 window around the projected cube. At most three faces are
// visible and each is flat-lit, so an untextured cube yields at most three
// green levels; requiring eight 4-wide levels proves the texture was sampled.
let verifyInterior (s: int64) : int64 =
    let mutable covered = 0
    let mutable levels = 0L
    let mutable low = 255
    let mutable high = 0
    let mutable y = 112
    while y < 272 do
        let mutable x = 192
        while x < 320 do
            let pixel = pixelAt s x y
            if colorError pixel 51 51 51 > 8 then
                let green = (pixel >>> 8) &&& 255
                covered <- covered + 1
                levels <- levels ||| (1L <<< (green >>> 2))
                if green < low then low <- green
                if green > high then high <- green
            x <- x + 2
        y <- y + 2
    // 5120 samples; a quarter must differ clearly from the background.
    if covered < 1280 then 101L
    elif high - low < 32 then 102L
    elif countBits levels < 8 then 102L
    else 0L

let verifyFrame (s: int64) : int64 =
    let status = verifyCorners s
    if status <> 0L then status else verifyInterior s
#else
let verifyFrame (s: int64) : int64 =
    if colorError (pixelAt s 10 10) 15 23 41 > 4 then 100L
    elif colorError (pixelAt s 160 120) 255 64 64 > 4 then 101L
    elif colorError (pixelAt s 100 70) 255 64 64 > 4 then 102L
    elif colorError (pixelAt s 80 190) 0 230 166 > 4 then 103L
    else 0L
#endif

// ---- Frame loop -----------------------------------------------------------

let renderFrame (s: int64) (assets: int64) (frame: int64) : int64 =
#if CUBE
    copy (rd (s + InputPtr)) (assets + rd (assets + 48L) + frame * 64L) 64L
#endif
    // Clear the readback so an earlier frame can never satisfy verification.
    zero (rd (s + ReadbackPtr)) ColorBytes
    let mutable status = submitAndWait s 93L
    if status = 0L then status <- verifyFrame s
#if RBT_WINDOW
    // recordReadback left the color image in TRANSFER_SRC_OPTIMAL.
    if status = 0L then
        if int (presentImage (rd (s + Device)) (rd (s + Color))) <> 0 then
            status <- 110L
#endif
    status

let renderFrames (s: int64) (assets: int64) (first: int64) (count: int64) : int64 =
    let mutable status = createPool s
    if status = 0L then status <- createCommand s
    if status = 0L then status <- createFence s
#if CUBE
    if status = 0L then status <- uploadTexture s
#endif
    if status = 0L then status <- recordRender s
    let mutable frame = first
    let last = first + count
    while status = 0L && frame < last do
        status <- renderFrame s assets frame
        frame <- frame + 1L
    status

// Destroying the pool also frees its command buffer.
let releaseCommands (s: int64) : unit =
    let device = rd (s + Device)
    if rd (s + Fence) <> 0L then
        vkDestroyFence device (rd (s + Fence)) 0L
        wr (s + Fence) 0L
    if rd (s + Pool) <> 0L then
        vkDestroyCommandPool device (rd (s + Pool)) 0L
        wr (s + Pool) 0L
        wr (s + Command) 0L

// Runs the renderer on zeroed scratch. A nonzero dst receives the last frame,
// and only after that frame has passed verification.
let execute (s: int64) (assets: int64) (first: int64) (count: int64) (dst: int64) : int64 =
    let mutable status = VkDevice.setup s assets
    let deviceReady = status
    if status = 0L then status <- VkPipeline.setup s assets
    if status = 0L then status <- renderFrames s assets first count
    if status = 0L && dst <> 0L then
        copy dst (rd (s + ReadbackPtr)) ColorBytes
    if rd (s + Device) <> 0L then
        let idle = int (vkDeviceWaitIdle (rd (s + Device)))
        if idle <> 0 && status = 0L then status <- 118L
        releaseCommands s
    // Pipeline objects can exist only once device setup has succeeded.
    if deviceReady = 0L then VkPipeline.release s
    VkDevice.release s
    status

// ---- Entry points ---------------------------------------------------------

#if VK_CAPTURE
let captureArgumentsValid (s: int64) (frame: int64) (dst: int64) (capacity: int64) : int =
    if s <= 0L || dst <= 0L then 0
    elif (s &&& 7L) <> 0L || (dst &&& 7L) <> 0L then 0
    elif frame < 0L || frame >= FrameCount then 0
    elif capacity < ColorBytes then 0
    // Scratch and output must not overlap.
    elif s < dst && dst - s < ScratchBytes then 0
    elif dst <= s && s - dst < ColorBytes then 0
    else 1

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_demo_capture")>]
let capture (s: int64) (frame: int64) (dst: int64) (capacity: int64) : int64 =
    if captureArgumentsValid s frame dst capacity = 0 then
        80L
    else
        let assets = assetAddress ()
        if assets = 0L then
            96L
        else
            zero s ScratchBytes
            execute s assets frame 1L dst
#else
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_demo_main")>]
let run () : int64 =
    let assets = assetAddress ()
    if assets = 0L then
        96L
    else
        let s = rbt_pal_alloc_pages 0L 2L 2L
        if s <= 0L then
            81L
        else
            zero s ScratchBytes
            let status = execute s assets 0L FrameCount 0L
            let freed = int (rbt_pal_free_pages s 2L)
            if status = 0L && freed <> 0 then 119L else status
#endif
