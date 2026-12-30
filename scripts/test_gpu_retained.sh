#!/usr/bin/env bash
# Compose desktop images with the driver's own code, and compare every pixel.
#
#   scripts/test_gpu_retained.sh                  enforce the retained-damage budgets
#   scripts/test_gpu_retained.sh OLD/VirtioHost.fs  the same scenes, only measured
#   VIRGL=1 scripts/test_gpu_retained.sh [FILE]   draw on the host's libvirglrenderer
#
# Everything from vgpuComposeImages down to the encoded request is production code,
# including the snapshot, dirty regions, actor, resize and CPU present queue. The
# adapters are kernel memory, the lock, image lookup, and the device behind vgpuPost.
# That device runs each request on byte arrays, or on virglrenderer. No VM.
#
# Uploads are bytes transferred from the guest, and blits are bytes copied within the
# GPU. A flush (0x104) only announces changed pixels, so it is measured in pixels.
set -eu
host=${1:-}
[ -z "$host" ] || host=$(realpath -- "$host")
cd "$(dirname "$0")/.."
enforce=false
if [ -z "$host" ]; then
    host=drivers/graphics/VirtioHost.fs
    enforce=true
fi
virgl=false
[ "${VIRGL:-0}" != 1 ] || virgl=true
testfile=$(mktemp --suffix=.fsx)
log=$(mktemp)
trap 'rm -f "$testfile" "$log"' EXIT

# Print FILE from the line that starts with FIRST up to the one that starts with NEXT.
upto() { sed -n "/^$2 /,/^$3 /{ /^$3 /!p; }" "$1"; }

{
for file in lib/driver/Device.fs lib/protocols/VirtioGpuWire.fs drivers/graphics/gpu_virtio.fs \
            drivers/graphics/VirtioActor.fs services/graphics/gpu_render_seam.fs; do
    printf '#load "%s/%s"\n' "$PWD" "$file"
done
printf 'let enforce = %s\nlet virgl = %s\n' "$enforce" "$virgl"
cat <<'FS'
open System.Collections.Generic
open System.Runtime.InteropServices
open GpuRenderSeam
[<Measure>] type bytes
[<Measure>] type pages
[<Measure>] type ms
[<Measure>] type us
[<Measure>] type irqwait
type KPtr = int // offset into memory
type MmioBase = int64
let check condition msg = if not condition then failwith msg

let memory = Array.zeroCreate<byte> (6000 * 4096)
let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let kRd32 p off = System.BitConverter.ToInt32(memory, kAdd p off)
let kRd64 p off = System.BitConverter.ToInt64(memory, kAdd p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kWr64 p off (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) = System.Array.Copy(memory, src, memory, dst, int n)
let kForwardBytes (dst: KPtr) (src: KPtr) (n: int64) = System.Array.Copy(memory, src, memory, dst, int n)
let kZero (p: KPtr) (n: int<bytes>) = System.Array.Clear(memory, p, int n)
let pageBytes = 4096<bytes>
let bytesI64 (n: int<bytes>) = int64 n * 1L<bytes>
let bytesToPagesCeil (n: int64<bytes>) = int ((int64 n + 4095L) / 4096L) * 1<pages>
let dmaBase = 0x100000000L // so that a DMA address cannot pass for a pointer
let dmaOfKva (p: KPtr) = dmaBase + int64 p
let dmaRaw (a: int64) = a
let mmioOf (a: int64) : MmioBase = a

let pageUsed = Array.init (memory.Length / 4096) (fun i -> i = 0)
let vqAllocPages (count: int<pages>) : KPtr =
    let n = int count
    let mutable first = 1
    let mutable run = 0
    while run < n do
        check (first + run < pageUsed.Length) "the fixture is out of pages"
        if pageUsed.[first + run] then
            first <- first + run + 1
            run <- 0
        else run <- run + 1
    for i = first to first + n - 1 do pageUsed.[i] <- true
    System.Array.Clear(memory, first * 4096, n * 4096)
    first * 4096
let pageAllocK () = vqAllocPages 1<pages>
let pageAllocContiguousK n = vqAllocPages (n * 1<pages>)
let backings = Dictionary<int, struct (KPtr * int)>() // device resource -> address, length
let pageFreeContiguousK (p: KPtr) (count: int<pages>) =
    for struct (start, _) in backings.Values do check (start <> p) "freed the backing of a live resource"
    for i = p / 4096 to p / 4096 + int count - 1 do
        check pageUsed.[i] "freed a free page"
        pageUsed.[i] <- false
    System.Array.Fill(memory, 0xDDuy, p, int count * 4096)

let deadlineNever = System.Int64.MaxValue
let deadlineInMs (n: int64<ms>) = int64 n
let deadlineInUs (n: int64<us>) = int64 n
let deadlinePassed (d: int64) = d <> deadlineNever // every finite deadline is due
let gpuYieldPoint () = ()
let driverLog = System.Text.StringBuilder() // shown if a check fails
let putS (s: string) = driverLog.Append(s) |> ignore
let putd (v: int) = driverLog.Append(v) |> ignore
let putx32 (v: int) = driverLog.Append(v.ToString("x")) |> ignore
let nl () = driverLog.Append('\n') |> ignore
FS
sed -n '/^let kCopyRows /,/^$/p' os/mem.fs
sed -n '/^let mutable gpuFbAddr /,/^let gpuSetFb /p; /^let gpuMin /p; /^let gpuMax /p; /^let gpuClamp /p
/^let private gpuRegionMax /,/^\/\/ XRGB8888/p' drivers/graphics/gpu_drv.fs
upto "$host" 'module V' 'let private vgpuTryLock'
cat <<'FS'

// One thread, so a contended lock is an error rather than a wait.
let mutable locked = false
let vgpuTryLock () =
    if locked then false
    else
        locked <- true
        true
let vgpuLock () = check (vgpuTryLock ()) "the command page is already locked"
let vgpuUnlock () =
    check locked "unlocked a free command page"
    locked <- false
let actor = Actor.create ()
let rtActorInvoke (_: int64) (_: int64) (_: int64) word =
    check locked "called the actor without the command-page lock"
    actor word
FS
upto "$host" 'let vgpuIsVirglReady' 'let private vgpuPublish'
cat <<'FS'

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
extern void virgl_renderer_ctx_detach_resource(int ctx, int id)
[<DllImport(lib)>]
extern int virgl_renderer_submit_cmd(int[] words, int ctx, int length)
[<DllImport(lib)>]
extern int virgl_renderer_transfer_write_iov(int id, int ctx, int level, int stride, int layer, int[] box, int64 offset, nativeint[] iov, int count)
[<DllImport(lib)>]
extern int virgl_renderer_transfer_read_iov(int id, int ctx, int level, int stride, int layer, int[] box, int64 offset, nativeint[] iov, int count)
[<DllImport("libGL.so.1")>]
extern void glFinish()
[<DllImport("libGL.so.1")>]
extern nativeint glGetString(uint32 name)
let succeeded name status = if status <> 0 then failwithf "renderer: %s returned %d" name status

// ---- The device ----

let bgra, rgba = renderVirglFormat RENDER_FMT_BGRA8_UNORM, renderVirglFormat RENDER_FMT_RGBA8_UNORM
type Resource = { Format: int; Width: int; Height: int; Pixels: byte[] } // no pixels here with virglrenderer
let resources = Dictionary<int, Resource>()
let createResource id format width height bind flags =
    let pixels = if virgl then [||] else Array.zeroCreate<byte> (width * height * 4)
    resources.Add(id, { Format = format; Width = width; Height = height; Pixels = pixels })
    if virgl then
        virgl_renderer_resource_create([| id; RENDER_TARGET_TEX2D; format; bind; width; height; 1; 1; 0; 0; flags |], 0n, 0)
        |> succeeded "resource create"
let pinned (data: byte[]) action =
    let pin = GCHandle.Alloc(data, GCHandleType.Pinned)
    try action (pin.AddrOfPinnedObject())
    finally pin.Free()
let inside (r: Resource) x y w h = x >= 0 && y >= 0 && w > 0 && h > 0 && x <= r.Width - w && y <= r.Height - h
// Copy one box from `length` bytes at `start`. Rows are the resource's width apart,
// which is also what QEMU's stride of 0 means to virglrenderer.
let upload id x y w h (data: byte[]) start length offset =
    let r = resources.[id]
    let stride = r.Width * 4
    check (inside r x y w h) "transfer outside its resource"
    check (offset >= 0 && offset + (h - 1) * stride + w * 4 <= length) "transfer outside its backing"
    if virgl then
        pinned data (fun address ->
            virgl_renderer_transfer_write_iov(id, 0, 0, 0, 0, [| x; y; 0; w; h; 1 |], int64 offset, [| address + nativeint start; nativeint length |], 1)
            |> succeeded "transfer")
    else
        for row = 0 to h - 1 do
            System.Array.Copy(data, start + offset + row * stride, r.Pixels, ((y + row) * r.Width + x) * 4, w * 4)
let readback id =
    let r = resources.[id]
    if not virgl then Array.copy r.Pixels
    else
        let data = Array.create (r.Width * r.Height * 4) 0xA5uy
        pinned data (fun address ->
            virgl_renderer_transfer_read_iov(id, 0, 0, r.Width * 4, data.Length, [| 0; 0; 0; r.Width; r.Height; 1 |], 0L, [| address; nativeint data.Length |], 1)
            |> succeeded "readback")
        data

type Event = { Op: int; Fenced: bool; Boxes: struct (int * int * int * int) list } // x, y, w, h
let events = ResizeArray<Event>()
let attached = HashSet<int>()
let mutable contextLive = false
let mutable scanout = 0
let mutable refuseOp = 0  // refuse, without running it,
let mutable refuseNth = 0 // the nth command with this opcode from now

// Check one encoded blit, and execute it unless virglrenderer will. Returns its
// destination. The desktop is Y_0_TOP, so its coordinates are top-left in both cases.
let blit (words: int[]) q =
    let at i = words.[q + i]
    check (at 0 = (VIRGL_CCMD_BLIT ||| ((RENDER_IMAGE_BLIT_WORDS - 1) <<< 16)) && at 1 = 7) "not an RGB blit"
    for i in [ 2; 3; 5; 9; 14; 18 ] do check (at i = 0) "blit has a scissor, level or layer"
    check (at 12 = 1 && at 21 = 1 && at 10 = at 19 && at 11 = at 20) "blit scales"
    check (at 4 = scanout && at 13 <> scanout && attached.Contains(at 4) && attached.Contains(at 13)) "blit names the wrong resources"
    let dst, src = resources.[at 4], resources.[at 13]
    check (at 6 = dst.Format && at 15 = src.Format) "blit has another format than its resource"
    let dx, dy, w, h, sx, sy = at 7, at 8, at 10, at 11, at 16, at 17
    check (inside dst dx dy w h && inside src sx sy w h) "blit outside a resource"
    if not virgl then
        let blue = if src.Format = rgba then 2 else 0
        for row = 0 to h - 1 do
            for column = 0 to w - 1 do
                let d = ((dy + row) * dst.Width + dx + column) * 4
                let s = ((sy + row) * src.Width + sx + column) * 4
                dst.Pixels.[d] <- src.Pixels.[s + blue]
                dst.Pixels.[d + 1] <- src.Pixels.[s + 1]
                dst.Pixels.[d + 2] <- src.Pixels.[s + 2 - blue]
    struct (dx, dy, w, h)

let displayWidth, displayHeight = 1216, 800
let execute (cmd: KPtr) =
    let word off = System.BitConverter.ToInt32(memory, cmd + off)
    let op, context, id = word 0, word 16, word 24
    let box () = [ struct (word 24, word 28, word 32, word 36) ]
    if op >= 0x200 then check (context = V.desktopContext && contextLive = (op <> 0x200)) "wrong context, or wrong state"
    match op with
    | 0x100 ->
        let reply = kAdd cmd vgpuCmdRespOff
        kWr32 reply 32<bytes> displayWidth
        kWr32 reply 36<bytes> displayHeight
        kWr32 reply 40<bytes> 1
        []
    | 0x101 ->
        createResource id (word 28) (word 32) (word 36) RENDER_BIND_RENDER_TARGET 1 // as QEMU does: Y_0_TOP
        []
    | 0x102 ->
        check (not (attached.Contains id) && resources.Remove id && id <> scanout) "released a resource in use"
        backings.Remove id |> ignore
        if virgl then virgl_renderer_resource_unref id
        []
    | 0x103 ->
        scanout <- word 44
        check (resources.[scanout].Width = word 32 && resources.[scanout].Height = word 36) "scanout has another size"
        []
    | 0x104 ->
        check (word 40 = scanout && inside resources.[scanout] (word 24) (word 28) (word 32) (word 36)) "bad flush"
        box ()
    | 0x105 ->
        let struct (start, length) = backings.[word 48]
        upload (word 48) (word 24) (word 28) (word 32) (word 36) memory start length (int (kRd64 cmd 40<bytes>))
        box ()
    | 0x106 ->
        backings.Add(id, struct (int (kRd64 cmd 32<bytes> - dmaBase), word 40))
        []
    | 0x200 ->
        if virgl then virgl_renderer_context_create(context, 3, "RBT") |> succeeded "context create"
        contextLive <- true
        []
    | 0x201 ->
        if virgl then virgl_renderer_context_destroy context
        attached.Clear()
        contextLive <- false
        []
    | 0x202 ->
        check (resources.ContainsKey id && attached.Add id) "attached an unknown resource, or one twice"
        if virgl then virgl_renderer_ctx_attach_resource(context, id)
        []
    | 0x203 ->
        check (attached.Remove id) "detached a resource that was not attached"
        if virgl then virgl_renderer_ctx_detach_resource(context, id)
        []
    | 0x207 ->
        let words = Array.init (id / 4) (fun i -> word (32 + i * 4))
        check (words.Length > 0 && words.Length % RENDER_IMAGE_BLIT_WORDS = 0) "submission is not a list of blits"
        let boxes = List.init (words.Length / RENDER_IMAGE_BLIT_WORDS) (fun i -> blit words (i * RENDER_IMAGE_BLIT_WORDS))
        if virgl then virgl_renderer_submit_cmd(words, context, words.Length) |> succeeded "submit"
        boxes
    | _ -> failwithf "unexpected command %x" op

// The queue: one request at a time, finished when posted and reaped by a poll.
let mutable reply = -1
let vgpuPost (reqLen: int<bytes>) (respLen: int<bytes>) =
    let grant = vgpuCall V.descriptor 0
    check (reply < 0 && D.requestBytes grant = int reqLen && D.responseBytes grant = int respLen) "request differs from the actor's grant"
    let op = kRd32 vgpuCmdBuf 0<bytes>
    if op = refuseOp then refuseNth <- refuseNth - 1
    if op = refuseOp && refuseNth = 0 then
        refuseOp <- 0
        reply <- 0x1200
    else
        let fenced = kRd32 vgpuCmdBuf 4<bytes> &&& 1 = 1
        let boxes = execute vgpuCmdBuf
        if virgl && fenced then glFinish()
        events.Add { Op = op; Fenced = fenced; Boxes = boxes }
        reply <- if op = 0x100 then V.displayReply else V.ok
    vgpuExpires <- deadlineInMs 2000L<ms>
    true
let vgpuPoll (_: int<bytes>) =
    check (reply >= 0) "polled an empty queue"
    let status = reply
    reply <- -1
    if vgpuCall V.complete status = 1 then status else vgpuFault ()
let vgpuWait respLen = vgpuPoll respLen

// Buffer handle -> device ID, VirGL format and size. An ID's pixels never change.
let handles = Dictionary<int, struct (int * int * int * int)>()
let vgpuImageLookupLocked (buf: int) : struct (int * int * int * int) =
    match handles.TryGetValue buf with
    | true, image -> image
    | _ -> struct (0, 0, 0, 0)
FS
upto "$host" 'let private vgpuCmd' 'let private vgpuConfig'
upto "$host" 'let private vgpuReportFailure' 'let private vgpuInstallWake'
upto "$host" 'let private vgpuStep' 'let private vgpuMode'
upto "$host" 'let private vgpuMode' 'let private vgpu3dSubmitStream'
upto "$host" 'let private vgpuPublishMode' 'let private vgpuReleaseFailedSetup'
upto "$host" 'let private vgpuModeTransaction' 'let private vgpuReserveInterrupt'
upto "$host" 'let private vgpuPresentRegion' 'let vgpuTrySetScanoutResource'
upto "$host" 'let private vgpuSetModeLocked' 'let mutable vgpuBound'
# Use the compositor's real subtract-and-pack path, including its fragment ordering.
upto services/graphics/Drawing.fs 'module Slices' '    let private solid'
sed -n '/^    let pack s =/,/^$/p' services/graphics/Drawing.fs
cat <<'FS'

// ---- Scenes ----

// Every paint and image has its own colors, and no pattern survives a flip or shift.
let mutable ink = 0
let damage x y w h =
    ink <- ink + 1
    for row = y to y + h - 1 do
        for column = x to x + w - 1 do
            let p = gpuFbK () + (row * gpuFbWidth + column) * 4
            memory.[p] <- byte (column * 3 + ink * 29)
            memory.[p + 1] <- byte (row * 5 + ink * 53)
            memory.[p + 2] <- byte (column + row * 7 + ink * 97)
            memory.[p + 3] <- byte (column + row + ink * 11)
    gpuMarkDirty x y w h

let art = Dictionary<int, byte[]>() // device ID -> its pixels as BGRA, for the reference
let mutable lastId = 100
let show handle format width height =
    lastId <- lastId + 1
    let pixels = Array.zeroCreate<byte> (width * height * 4)
    for y = 0 to height - 1 do
        for x = 0 to width - 1 do
            let p = (y * width + x) * 4
            pixels.[p] <- byte (x * 7 + lastId * 31)
            pixels.[p + 1] <- byte (y * 11 + x / 3 + lastId * 17)
            pixels.[p + 2] <- byte (x * 3 + y * 6 + lastId * 59)
            pixels.[p + 3] <- 255uy
    art.Add(lastId, pixels)
    let native = Array.copy pixels
    if format = rgba then
        for p in 0 .. 4 .. native.Length - 4 do
            native.[p] <- pixels.[p + 2]
            native.[p + 2] <- pixels.[p]
    createResource lastId format width height (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW) 0
    upload lastId 0 0 width height native 0 native.Length 0
    handles.[handle] <- struct (lastId, format, width, height)

let layer handle sx sy x y w h = [| handle; sx; sy; x; y; w; h |]

// The reference: the framebuffer, with each layer's RGB over it in order. A layer
// leaves alpha undefined, so there the actual alpha is accepted.
let compare name (layers: int[] list) (actual: byte[]) =
    let want = Array.sub memory (gpuFbK ()) (gpuFbWidth * gpuFbHeight * 4)
    check (actual.Length = want.Length) (name + ": wrong size")
    for l in layers do
        let struct (id, _, width, _) = handles.[l.[0]]
        let pixels = art.[id]
        for row = 0 to l.[6] - 1 do
            for column = 0 to l.[5] - 1 do
                let d = ((l.[4] + row) * gpuFbWidth + l.[3] + column) * 4
                let s = ((l.[2] + row) * width + l.[1] + column) * 4
                want.[d] <- pixels.[s]
                want.[d + 1] <- pixels.[s + 1]
                want.[d + 2] <- pixels.[s + 2]
                want.[d + 3] <- actual.[d + 3]
    if want <> actual then
        let p = (Seq.find (fun i -> want.[i] <> actual.[i]) (seq { 0 .. want.Length - 1 })) / 4
        failwithf "%s: BGRA at (%d,%d) is %A, not %A" name (p % gpuFbWidth) (p / gpuFbWidth)
            actual.[p * 4 .. p * 4 + 3] want.[p * 4 .. p * 4 + 3]

// The display shows a change only where it was flushed, so check that too.
let mutable screen = Array.empty<byte>
let mutable seen = 0
let verify name layers =
    let desktop = readback scanout
    for i = seen to events.Count - 1 do
        if events.[i].Op = 0x103 then screen <- Array.zeroCreate desktop.Length
        elif events.[i].Op = 0x104 then
            for struct (x, y, w, h) in events.[i].Boxes do
                for row = y to y + h - 1 do
                    let p = (row * gpuFbWidth + x) * 4
                    System.Array.Copy(desktop, p, screen, p, w * 4)
    seen <- events.Count
    compare (name + ", desktop") layers desktop
    compare (name + ", screen") layers screen

let boxes op (log: ResizeArray<Event>) = [ for e in log do if e.Op = op then yield! e.Boxes ]
let area list = list |> List.sumBy (fun (struct (_, _, w, h)) -> w * h)
let bytesOf op log = area (boxes op log) * 4
let written log = boxes 0x105 log @ boxes 0x207 log
// The area of the one box around all of these.
let hull list =
    let left = list |> List.map (fun (struct (x, _, _, _)) -> x) |> List.min
    let top = list |> List.map (fun (struct (_, y, _, _)) -> y) |> List.min
    let right = list |> List.map (fun (struct (x, _, w, _)) -> x + w) |> List.max
    let bottom = list |> List.map (fun (struct (_, y, _, h)) -> y + h) |> List.max
    (right - left) * (bottom - top)
// Is every pixel of the inner boxes in the union of the outer ones?
let covers (outer: struct (int * int * int * int) list) (inner: struct (int * int * int * int) list) =
    let mask = Array.zeroCreate<bool> (gpuFbWidth * gpuFbHeight)
    for struct (x, y, w, h) in outer do
        for row = y to y + h - 1 do Array.fill mask (row * gpuFbWidth + x) w true
    inner |> List.forall (fun (struct (x, y, w, h)) ->
        Seq.forall (fun row -> System.Array.IndexOf<bool>(mask, false, row * gpuFbWidth + x, w) < 0) (seq { y .. y + h - 1 }))
let compose (layers: int[] list) =
    let mark = events.Count
    let ok = vgpuComposeImages (Array.concat layers) layers.Length = 1
    check (not locked && reply < 0 && vgpuControlLive && vgpuVirgl) "the driver kept the lock or lost the device"
    struct (ok, events.GetRange(mark, events.Count - mark))

let run report name layers =
    let struct (ok, log) = compose layers
    check ok (name + ": composition failed")
    gpuDirtyClear () // as the compositor does
    let steps = log |> Seq.map (fun e -> List.tryFindIndex ((=) e.Op) [ 0x105; 0x207; 0x104 ]) |> Seq.choose id |> Seq.toList
    check (steps = List.sort steps) (name + ": expected transfers, then blits, then flushes")
    check (steps.IsEmpty || List.last steps = 2) (name + ": changed the desktop without a flush")
    for e in log do check (e.Fenced || (e.Op <> 0x105 && e.Op <> 0x207)) (name + ": unfenced transfer or blit")
    if report then
        printfn "%-36s upload %8d B in %3d, blit %8d B in %3d, flush %7d px in %2d" name
            (bytesOf 0x105 log) (boxes 0x105 log).Length (bytesOf 0x207 log) (boxes 0x207 log).Length
            (area (boxes 0x104 log)) (boxes 0x104 log).Length
    check (covers (boxes 0x104 log) (written log)) (name + ": wrote pixels without flushing them")
    verify name layers
    log

// A composition that may not trust the old desktop, by either driver.
let isFull name log =
    check (bytesOf 0x105 log = gpuFbWidth * gpuFbHeight * 4) (name + ": did not upload the whole desktop")
    check (covers (boxes 0x104 log) [ struct (0, 0, gpuFbWidth, gpuFbHeight) ]) (name + ": did not flush the whole desktop")
let full name layers =
    let log = run true name layers
    isFull name log
    if enforce then check (log.Exists(fun e -> e.Op = 0x103)) (name + ": did not select the desktop")
let settle layers =
    vgpuFootprintClear ()
    damage 0 0 1 1
    run false "starting scene" layers |> isFull "starting scene"

type Redraw =
    | Any     // some blits and a flush are needed; the pixels show whether they were enough
    | AtMost of int // the same, but only this many bytes of image are not on the desktop yet
    | NoBlit // the layers on the desktop are still right
    | Nothing // so is everything else
// `needed` bytes are uncovered now, and were damaged or under an image before.
let scene name needed redraw layers =
    let log = run true name layers
    if enforce then
        let sent = bytesOf 0x105 log
        if sent > needed then failwithf "%s: uploaded %d bytes, but only %d are needed" name sent needed
        let drawn = bytesOf 0x207 log
        match redraw with
        | Any -> ()
        | AtMost limit -> if drawn > limit then failwithf "%s: drew %d bytes, but only %d are needed" name drawn limit
        | NoBlit | Nothing -> check (drawn = 0) (name + ": drew unchanged images again")
        if redraw = Nothing then check (boxes 0x104 log).IsEmpty (name + ": flushed an unchanged screen")
        // While the region has room, it merges boxes only at no cost in pixels.
        // Beyond that it joins neighbors, but never needs more than the box around all.
        let writes, flushes = written log, boxes 0x104 log
        let limit = if writes.Length <= gpuRegionMax then area writes else hull writes
        if area flushes > limit then failwithf "%s: flushed %d pixels, but only %d are needed" name (area flushes) limit
        check (flushes.Length <= min gpuRegionMax writes.Length) (name + ": too many flushes")

let test () =
    vgpuCmdBuf <- vqAllocPages vgpuCmdBufPages
    let guard = vqAllocPages 1<pages>
    let commandEnd = vgpuCmdBuf + int vgpuCmdBufPages * 4096
    check (guard = commandEnd) "guard page is elsewhere"
    // The fixture has no exports or client contexts, so nothing may write from there on.
    let foreign = vgpuCmdBuf + int vgpuExportOff
    System.Array.Fill(memory, 0xA5uy, foreign, guard + 4096 - foreign)
    vgpuEntry <- 1L
    vgpuControlLive <- true
    vgpuVirgl <- true
    vgpuLock ()
    let struct (ok, fb, backing, _, _) = vgpuModeTransaction true 0
    check ok "boot mode failed"
    vgpuPublishMode fb backing displayWidth displayHeight
    vgpuUnlock ()
    let W, H = displayWidth, displayHeight
    show 1 bgra W H
    show 2 rgba 500 400
    show 3 bgra 640 480
    let window = layer 2 0 0 300 200 500 400

    damage 0 0 W H
    full "first composition" [ window ]
    if virgl then printfn "renderer: %s" (Marshal.PtrToStringAnsi(glGetString 0x1F01u))

    let corners () =
        damage 0 0 8 8
        damage (W - 8) (H - 8) 8 8
    corners ()
    scene "two distant corners" (2 * 8 * 8 * 4) NoBlit [ window ]
    damage 320 220 40 30
    scene "unchanged, covered damage" 0 Nothing [ window ]
    damage 40 20 40 30
    scene "unchanged, uncovered damage" (40 * 30 * 4) NoBlit [ window ]
    for i = 0 to 19 do damage (i * 60) (if i % 2 = 0 then 10 else 700) 6 6
    let mutable merged = 0
    for i = 0 to gpuDirtyCount () - 1 do
        let struct (x, y, x1, y1) = gpuDirtyBox i
        merged <- merged + (x1 - x) * (y1 - y) * 4
    scene "more boxes than a region holds" merged NoBlit [ window ]

    // A full-screen image with a hole for the cursor, split as Slices.subtract does.
    let cursor = 24
    let around x y =
        let right, bottom = x + cursor, y + cursor
        [ layer 1 0 0 0 0 W y
          layer 1 0 bottom 0 bottom W (H - bottom)
          layer 1 0 y 0 y x cursor
          layer 1 right y right y (W - right) cursor ]
    settle (around 100 100)
    let mutable old = struct (100, 100)
    // Only the part of the old hole outside the new one lacks its image.
    for name, x, y, restored in
        [ "cursor moves far away", 1000, 650, cursor * cursor
          "cursor moves 5 right, 3 down", 1005, 653, cursor * cursor - (cursor - 5) * (cursor - 3)
          "cursor moves 5 right", 1010, 653, 5 * cursor
          "cursor moves 5 down", 1010, 658, 5 * cursor
          "cursor moves far back", 100, 100, cursor * cursor ] do
        let struct (oldX, oldY) = old
        damage oldX oldY cursor cursor
        damage x y cursor cursor
        scene name (cursor * cursor * 4) (AtMost (restored * 4)) (around x y)
        old <- struct (x, y)

    let left, right = layer 2 30 20 100 100 400 300, layer 3 0 0 520 100 400 300
    settle [ left; right ]
    damage 300 150 400 100
    scene "damage across a 20 pixel gap" (20 * 100 * 4) Any [ left; right ]

    let cover = layer 3 60 50 850 500 200 150
    settle [ window ]
    damage 850 500 200 150
    scene "image covers damage" 0 Any [ window; cover ]
    damage 900 550 40 40
    scene "damage under the cover" 0 Nothing [ window; cover ]
    damage 0 0 8 8
    scene "reveal, unrelated damage" (200 * 150 * 4 + 8 * 8 * 4) Any [ window ]

    // The image hangs over the left edge by 40 pixels, then stands 10 to its right.
    settle [ layer 3 40 30 0 600 340 200 ]
    damage 100 650 8 8
    scene "clipped image leaves the edge" (10 * 200 * 4) Any [ layer 3 0 30 10 600 340 200 ]

    // The same at the far corner, which uncovers an L along both edges.
    settle [ layer 3 0 0 (W - 200) (H - 100) 200 100 ]
    scene "clipped image leaves the corner" ((200 * 100 - 190 * 90) * 4) Any
        [ layer 3 0 0 (W - 240) (H - 120) 230 110 ]

    let a, b = layer 2 0 0 100 100 200 150, layer 3 0 0 1000 600 200 150
    settle [ a; b ]
    scene "two distant images change" 0 (AtMost (2 * 200 * 150 * 4))
        [ layer 2 7 5 100 100 200 150; layer 3 7 5 1000 600 200 150 ]
    settle [ a; b ]
    damage 400 20 40 30
    scene "move, unrelated damage" (200 * 150 * 4 + 40 * 30 * 4) Any [ layer 2 0 0 500 100 200 150; b ]
    settle [ a; b ]
    damage 110 110 10 10
    scene "removal, covered damage" (200 * 150 * 4) Any [ a ]

    let under, over = layer 2 0 0 200 200 300 200, layer 3 0 0 350 300 300 200
    settle [ under; over ]
    damage 360 310 8 8
    scene "reorder overlapping images" 0 (AtMost (150 * 100 * 4)) [ over; under ]
    damage 360 310 8 8
    scene "remove the overlapping image" ((300 * 200 - 150 * 100) * 4) (AtMost (150 * 100 * 4)) [ over ]

    // Overlaps: a layer that did not change can still be hidden, or need drawing again.
    settle [ under ]
    damage 360 310 8 8
    scene "new image over a stable one" 0 (AtMost (300 * 200 * 4)) [ under; over ]
    damage 360 310 8 8
    scene "lower changes, upper is stable" 0 (AtMost ((300 * 200 - 150 * 100) * 4))
        [ layer 2 7 5 200 200 300 200; over ]

    // A fully hidden image is validated, not drawn. On reveal the desktop may
    // have no remaining pixels of that source, even if its identity is stable.
    let hidden = layer 2 0 0 320 220 200 120
    let blind = layer 3 0 0 320 220 200 120
    settle [ blind ]
    scene "unchanged front hides a new layer" 0 Nothing [ hidden; blind ]
    scene "previously hidden image revealed" 0 (AtMost (200 * 120 * 4)) [ hidden ]
    scene "reveal remains visible" 0 Nothing [ hidden ]
    let blinds = [ layer 3 0 0 320 220 100 120; layer 3 100 0 420 220 100 120 ]
    settle (hidden :: blinds)
    let uncovered = run true "reveal behind adjacent covers" [ hidden ]
    if enforce then
        check ((boxes 0x105 uncovered).IsEmpty &&
               boxes 0x207 uncovered = [ struct (320, 220, 200, 120) ] &&
               area (boxes 0x104 uncovered) = 200 * 120) "replayed the old cuts of a fully hidden image"

    // Multiple small independent occluders on a live desktop image. Closing both
    // must not repaint the strip of unchanged content between their old positions.
    let sliced (fronts: int[] list) =
        let s = Slices.create ()
        Slices.add s 1 0 0 0 0 W H W H
        for l in fronts do
            Slices.subtract s l.[3] l.[4] (l.[3] + l.[5]) (l.[4] + l.[6])
            Slices.add s l.[0] l.[1] l.[2] l.[3] l.[4] l.[5] l.[6] 500 400
        check (not (Slices.overflowed s)) "lost a compositor slice"
        let packed = Slices.pack s
        List.init (Slices.count s) (fun i -> Array.sub packed (7 * i) 7)
    let floating x = layer 2 70 30 x 300 60 40
    let pair = sliced [ floating 20; floating 1110 ]
    settle pair
    scene "reveal under distant windows" 0 (AtMost (2 * 60 * 40 * 4)) (sliced [])
    scene "show two retained windows" 0 (AtMost (2 * 60 * 40 * 4)) pair
    scene "move both retained windows" 0 (AtMost (4 * 60 * 40 * 4))
        (sliced [ floating 200; floating 900 ])

    // The same image and destination, but another part of the image.
    settle [ layer 3 0 0 300 200 200 150 ]
    damage 0 0 8 8
    scene "same place, another source" (8 * 8 * 4) (AtMost (200 * 150 * 4)) [ layer 3 7 5 300 200 200 150 ]

    // Two halves, then two uneven rows: other slices, but each pixel keeps its source.
    settle [ layer 2 0 0 300 200 250 400; layer 2 250 0 550 200 250 400 ]
    damage 540 340 20 20
    scene "other slices of the same image" 0 Nothing
        [ layer 2 0 0 300 200 500 150; layer 2 0 150 300 350 500 250 ]

    // Another image filled the hole in this one, so only the hole is new.
    settle [ layer 2 0 0 300 200 500 100
             layer 2 0 160 300 360 500 240
             layer 2 0 100 300 300 200 60
             layer 2 280 100 580 300 220 60
             layer 3 0 0 500 300 80 60 ]
    damage 510 310 8 8
    scene "image fills its own hole" 0 (AtMost (80 * 60 * 4)) [ window ]

    // Damage across the seam of two images is in neither, but both together cover it.
    let west, east = layer 2 0 0 100 100 400 300, layer 3 0 0 500 100 400 300
    settle [ west; east ]
    damage 450 150 100 100
    scene "damage across a seam" 0 Nothing [ west; east ]
    damage 450 150 100 100
    scene "one side of the seam changes" 0 (AtMost (400 * 300 * 4)) [ west; layer 3 9 0 500 100 400 300 ]

    settle [ window ]
    show 2 rgba 500 400
    damage 320 220 8 8
    scene "same handle, another image" 0 Any [ window ]

    // CPU presents, through the driver's synchronous and queued paths.
    damage 40 20 40 30
    check (vgpuDoFlush 40 20 40 30 = 1) "CPU flush failed"
    gpuDirtyClear ()
    verify "CPU flush" [ window ]
    damage 0 0 8 8
    full "after a CPU flush" [ window ]
    for name, queue in [ "active batch", vgpuActive; "pending batch", vgpuPending ] do
        settle [ window ]
        damage 320 220 8 8
        gpuRegionAdd (queue ()) 0 0 10 10
        full name [ window ]
    vgpuAsync <- true
    for x in [ 40; 80 ] do // the second one waits for the first
        damage x 20 30 30
        check (vgpuQueueDirty () = 1) "CPU present was not queued"
        gpuDirtyClear ()
    check (vgpuPresenting && gpuRegionCount (vgpuActive ()) = 1 && gpuRegionCount (vgpuPending ()) = 1) "expected two CPU batches"
    damage 0 0 8 8
    full "over queued CPU presents" [ window ]
    let mark = events.Count
    vgpuPresentService true
    check (events.Count = mark && not vgpuPresenting) "a superseded CPU batch ran after the composition"

    // Refuse one command of an update that needs three flushes: the two corners, and the
    // moved image with the strip it uncovers. Was the command sent, and so refused?
    let moved = layer 2 0 0 320 200 500 400
    let refused name op nth =
        settle [ window ]
        corners ()
        refuseOp <- op
        refuseNth <- nth
        let struct (ok, log) = compose [ moved ]
        if refuseOp <> 0 then // one bounding box has no second transfer or flush
            check (not enforce && ok && nth = 2) (name + ": never sent")
            refuseOp <- 0
            gpuDirtyClear ()
            verify name [ moved ]
            false
        else
            check (not ok) (name + ": the composition succeeded")
            check (nth = 1 || bytesOf 0x105 log > 0) (name + ": failed before any transfer")
            // The log has only the commands that were not refused.
            let sent = log.FindAll(fun e -> e.Op = op).Count
            check (sent = nth - 1) (name + ": did not stop at the failure")
            check (op = 0x104 || (boxes 0x104 log).IsEmpty) (name + ": flushed after the failure")
            true

    // A failed composition falls back to the framebuffer alone, all of it.
    for op, nth in [ 0x207, 1; 0x104, 1; 0x104, 2 ] do
        let name = sprintf "CPU fallback after %x number %d" op nth
        if refused name op nth then
            let mark = events.Count
            let mutable steps = 0
            while vgpuDue <> deadlineNever do
                steps <- steps + 1
                check (steps < 10) (name + " does not finish")
                vgpuPresentService true
            isFull name (events.GetRange(mark, events.Count - mark))
            verify name []
            full (sprintf "after the fallback, %x number %d" op nth) [ moved ]
    vgpuAsync <- false

    // Without that fallback, the next composition must not trust the old one.
    for op, nth in [ 0x105, 1; 0x105, 2; 0x207, 1; 0x104, 1; 0x104, 2 ] do
        if refused (sprintf "refused command %x, number %d" op nth) op nth then
            full (sprintf "retry after %x number %d" op nth) [ moved ]

    // Bad requests must not reach the device, even behind a good layer.
    handles.[8] <- struct (1, bgra, W, H) // the desktop itself
    let huge = System.Int32.MaxValue
    for name, bad, count in
        [ "overflowing position", layer 2 0 0 huge 200 500 400, 2
          "overflowing size", layer 2 0 0 300 200 huge 400, 2
          "empty layer", layer 2 0 0 300 200 0 400, 2
          "negative position", layer 2 0 0 300 (-1) 500 400, 2
          "source outside its image", layer 2 1 0 300 200 500 400, 2
          "stale handle", layer 9 0 0 300 200 500 400, 2
          "reserved resource", layer 8 0 0 300 200 500 400, 2
          "no layers", window, 0
          "more layers than given", window, 3 ] do
        let mark = events.Count
        check (vgpuComposeImages (Array.append window bad) count = 0) (name + " was accepted")
        check (events.Count = mark && not locked) (name + " reached the device")
    gpuDirtyClear ()
    damage 0 0 8 8
    full "after rejected requests" [ window ]
    let mark = events.Count
    check (vgpuComposeImages (Array.append (layer 9 0 0 320 220 200 120) blind) 2 = 0)
          "accepted a hidden revoked image"
    check (events.Count = mark && not locked) "a hidden revoked image reached the device"
    full "after hidden rejection" [ window ]

    // A backdrop behind many holes can need more split blits than fit the
    // planner. Discard the partial result, not the CPU upload below it.
    let backdrop = layer 1 0 0 0 0 W 500
    let patches = List.init 64 (fun i -> layer 2 0 0 (i * 18) 180 8 8)
    settle (backdrop :: patches)
    damage 20 700 8 8
    scene "fragmented reveal" (8 * 8 * 4) (AtMost (W * 500 * 4)) [ backdrop ]
    scene "stable after fragmented reveal" 0 Nothing [ backdrop ]

    // The largest retained footprint, and one more. Tiles are 8 pixels, 12 apart.
    let tiles n = List.init n (fun i -> layer 1 (i % 100 * 7) (i / 100 * 5) (i % 100 * 12) (i / 100 * 12) 8 8)
    let most = vgpuFootprintMax
    check (most > 0 && most / 100 * 12 + 8 <= H && (most + 1) * RENDER_IMAGE_BLIT_WORDS * 4 <= RENDER_MAX_SUBMIT_BYTES)
          "the footprint bound does not suit these tiles"
    settle (tiles most)
    damage 2 2 4 4
    scene (sprintf "%d images, covered damage" most) 0 Nothing (tiles most)
    damage 8 0 4 8
    scene (sprintf "%d images, damage between" most) (4 * 8 * 4) NoBlit (tiles most)
    scene (sprintf "%d images change" most) 0 (AtMost (most * 8 * 8 * 4))
        (tiles most |> List.map (fun l -> layer l.[0] (l.[1] + 3) l.[2] l.[3] l.[4] l.[5] l.[6]))
    settle (tiles (most + 1))
    damage 2 2 4 4
    full (sprintf "%d images are not retained" (most + 1)) (tiles (most + 1))

    // Thin strips cut a dirty desktop into cells, each its own upload. The driver plans
    // up to 129 of them. One more must upload everything and draw every strip again,
    // although the layers did not change and are few enough to retain.
    let strips columns rows =
        [ for i in 1 .. columns do yield layer 1 (i * 3) 0 (i * W / (columns + 1)) 0 2 H
          for i in 1 .. rows do yield layer 1 0 (i * 3) 0 (i * H / (rows + 1)) W 2 ]
    settle (strips 2 42)
    damage 0 0 W H
    scene "3 x 43 cells fit the plan" ((W - 2 * 2) * (H - 42 * 2) * 4) NoBlit (strips 2 42)
    settle (strips 9 12)
    damage 0 0 W H
    full "10 x 13 cells overflow the plan" (strips 9 12)

    // The driver's own resize, with the desktop still attached to its context.
    settle [ window ]
    for w, h in [ 1024, 768; W, H ] do
        check (vgpuDoSetMode w h 32 = 1 && gpuFbWidth = w && gpuFbHeight = h) "resize failed"
        damage 0 0 w h
        full (sprintf "resized to %dx%d" w h) [ window ]
        damage 0 0 8 8
        scene "damage after the resize" (8 * 8 * 4) NoBlit [ window ]

    for i = foreign to guard + 4095 do
        check (memory.[i] = 0xA5uy) "the footprint outgrew its storage"

try
    if virgl then
        let callbacks = GCHandle.Alloc([| 1n; 0n; 0n; 0n; 0n |], GCHandleType.Pinned)
        virgl_renderer_init(1n, 9, callbacks.AddrOfPinnedObject()) |> succeeded "init" // EGL, surfaceless
    try test ()
    finally if virgl then virgl_renderer_cleanup(1n)
with _ ->
    eprintfn "driver log:\n%O" driverLog
    reraise ()
printfn "PASS: every pixel of every scene on %s, %s" (if virgl then "virglrenderer" else "byte arrays")
    (if enforce then "within the retained-damage budgets" else "measured without budgets")
FS
} > "$testfile"
status=0
dotnet fsi --define:HOST_TEST --exec "$testfile" 2> "$log" || status=$?
cat "$log" >&2
# The renderer reports some errors only in its log.
if "$virgl" && grep -Eqi 'context error|illegal (command|resource|handle|surface)|GL error' "$log"; then
    echo "FAIL: the renderer reported an error" >&2
    exit 1
fi
exit "$status"
