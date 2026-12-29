#!/usr/bin/env bash
# Run the driver's Gpu/1 submissions on the host's libvirglrenderer, and compare
# scoped VirGL contexts with one context per submission. The submission code, the
# actor, the wire encoding and the split ring are the real ones. Only the kernel's
# memory, lock and buffer primitives are host adapters. No VM or rbt-gpu build.
# The renderer may be a CPU one, and fences are glFinish, not VirtIO interrupts.
set -eu
cd "$(dirname "$0")/.."
host=drivers/graphics/VirtioHost.fs
seam=services/graphics/gpu_render_seam.fs
if ! grep -q '^let renderGrantContext ' "$seam"; then
    echo "FAIL: $seam has no renderGrantContext, so there is no scoped path to test" >&2
    exit 1
fi
testfile=$(mktemp --suffix=.fsx)
log=$(mktemp)
trap 'rm -f "$testfile" "$log"' EXIT
{
for file in lib/driver/Device.fs lib/protocols/VirtioGpuWire.fs drivers/graphics/gpu_virtio.fs \
            drivers/graphics/VirtioActor.fs "$seam"; do
    printf '#load "%s/%s"\n' "$PWD" "$file"
done
cat <<'FS'
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.InteropServices
open GpuVirtio
open GpuRenderSeam
[<Measure>] type bytes
[<Measure>] type pages
[<Measure>] type ms
[<Measure>] type irqwait
type KPtr = int       // offset into memory
type DmaAddr = int64  // the same offset plus dmaBase, so that the two cannot be confused
type MmioBase = int64
type Event = WaitIrq of int<irqwait>
let check condition msg = if not condition then failwith msg

// Pinned, because the renderer keeps pointers to attached backing.
// Room for 16 MiB of kept vertex buffers, one more submission and its source.
let pageCount = 8192
let memory = Array.zeroCreate<byte> (pageCount * 4096)
let memoryPin = GCHandle.Alloc(memory, GCHandleType.Pinned)
let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let kRd16 p off = int (System.BitConverter.ToUInt16(memory, kAdd p off))
let kRd32 p off = System.BitConverter.ToInt32(memory, kAdd p off)
let kRd64 p off = System.BitConverter.ToInt64(memory, kAdd p off)
let kRdPtr p off : KPtr = int (kRd64 p off)
let kWr16 p off (value: int) = System.BitConverter.GetBytes(uint16 value).CopyTo(memory, kAdd p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kWr64 p off (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kWrPtr p off (value: KPtr) = kWr64 p off (int64 value)
let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) = System.Array.Copy(memory, src, memory, dst, int n)
let kZero (p: KPtr) (n: int<bytes>) = System.Array.Clear(memory, p, int n)
let pageBytes = 4096<bytes>
let bytesI64 (n: int<bytes>) = int64 n * 1L<bytes>
let bytesI32 (n: int64<bytes>) = int n * 1<bytes>
let bytesToPagesCeil (n: int64<bytes>) = int ((int64 n + 4095L) / 4096L) * 1<pages>
let pagesToBytes (n: int<pages>) = int64 n * 4096L * 1L<bytes>
let dmaBase = 0x100000000L
let dmaOfKva (p: KPtr) : DmaAddr = dmaBase + int64 p
let dmaRaw (a: DmaAddr) = a
let dmaRmb () = ()
let dmaWmb () = ()
let mmioOf (a: int64) : MmioBase = a
let putS (s: string) = printf "%s" s
let putd (v: int) = printf "%d" v
let putx32 (v: int) = printf "%x" v
let nl () = printfn ""
// The device below finishes each command inside its notification.
let deadlineNever = System.Int64.MaxValue
let deadlineInMs (_: int64<ms>) = deadlineNever
let deadlinePassed (_: int64) = false
let deadlineEarliest (a: int64) (b: int64) = min a b
let getMyPid () = 0
let cpuPause () = failwith "the driver waited for a finished command"
let syncUntil (_: Event) (_: int64) : int = failwith "the driver slept on a finished command"

// Pages. A page that the renderer can still reach must not be freed.
let pageUsed = Array.init pageCount (fun i -> i = 0)
let hostResources = Dictionary<int, struct (nativeint * KPtr * int)>() // iovec, backing, bytes
let allocations = Dictionary<KPtr, int>() // live allocation -> pages
let backingUser = Dictionary<KPtr, int>() // allocation -> serial of the one context that transfers with it
let allocationOf (p: KPtr) : KPtr =
    let mutable found = 0
    for KeyValue(start, pages) in allocations do
        if start <= p && p < start + pages * 4096 then found <- start
    check (found <> 0) "address is outside every live allocation"
    found
let vqAllocPages (count: int<pages>) : KPtr =
    let n = int count
    let mutable first = 1
    let mutable run = 0
    while run < n do
        check (first + run < pageCount) "the fixture is out of pages"
        if pageUsed.[first + run] then
            first <- first + run + 1
            run <- 0
        else run <- run + 1
    for i = first to first + n - 1 do pageUsed.[i] <- true
    allocations.Add(first * 4096, n)
    System.Array.Clear(memory, first * 4096, n * 4096)
    first * 4096
let pageFreeContiguousK (p: KPtr) (count: int<pages>) =
    let size = int count * 4096
    check (allocations.ContainsKey p && allocations.[p] = int count) "freed something other than one whole allocation"
    allocations.Remove p |> ignore
    backingUser.Remove p |> ignore
    for KeyValue(id, struct (iov, start, length)) in hostResources do
        if iov <> 0n && start < p + size && start + length > p then failwithf "freed the backing of resource %x" id
    for i = p / 4096 to p / 4096 + int count - 1 do
        check pageUsed.[i] "freed a free page"
        pageUsed.[i] <- false
    System.Array.Fill(memory, 0xDDuy, p, size)
FS
sed -n '/^let vqDescOff /,/^let vqInitQueue /{ /^let vqInitQueue /!p; }
/^let vqAllocDescQ /,/^\/\/ ====/p' drivers/virtio/virtio.fs
sed -n '/^module V = /,/^let private vgpuActive /{ /^let private vgpuActive /!p; }' "$host"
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
extern int virgl_renderer_resource_attach_iov(int id, nativeint iov, int count)
[<DllImport(lib)>]
extern void virgl_renderer_resource_detach_iov(int id, nativeint[] iov, int[] count)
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

// The device: it decodes each request from the ring and runs it on the renderer.
type HostCommand =
    { Opcode: int; Context: int; ReqBytes: int; Fenced: bool; Ticks: int64; ShaderCreates: int
      Resource: int      // the resource the command names, or 0
      Vertices: int[] }  // vertex buffers a stream binds
let history = ResizeArray<HostCommand>()
let contexts = Dictionary<int, HashSet<int>>()                     // context -> attached resources
let births = Dictionary<int, int>()                                // context -> serial, as its ID is recycled
let mutable lastBirth = 0
let shapes = Dictionary<int, int[]>()                              // last creation of an ID: ID, target, format, bind, width, ...
let written = HashSet<int>()                                       // buffers with uploaded contents
let boundVertices = ResizeArray<int>()                             // by the current stream
let mutable refuse = 0                                             // opcode whose next command fails without running
let objects = Dictionary<struct (int * int), struct (int * int)>() // context, handle -> type, resource
let longLived = HashSet<int>()                                     // device IDs that must stay unique
let mutable locked = false
let actor = Actor.create ()
let rtActorInvoke (_: int64) (_: int64) (_: int64) word =
    check locked "called the actor without the command-page lock"
    actor word
let attachedTo ctx =
    match contexts.TryGetValue ctx with
    | true, attached -> attached
    | _ -> failwithf "context %d does not exist" ctx
let succeeded name status = if status <> 0 then failwithf "renderer: %s returned %d" name status

// Check what a stream names against the state of its own context. Returns the
// number of shaders it creates.
let inspect ctx (words: int[]) =
    let attached = attachedTo ctx
    let resource id = if id <> 0 && not (attached.Contains id) then failwithf "context %d has no resource %x" ctx id
    let uses kind handle =
        if handle <> 0 then
            match objects.TryGetValue(struct (ctx, handle)) with
            | true, struct (found, id) when found = kind -> resource id
            | _ -> failwithf "context %d has no object %d of type %d" ctx handle kind
    let mutable shaders = 0
    let mutable pos = 0
    while pos < words.Length do
        let op, kind, len = words.[pos] &&& 255, (words.[pos] >>> 8) &&& 255, (words.[pos] >>> 16) &&& 0xffff
        let p = pos + 1
        check (p + len <= words.Length) "truncated packet reached the device"
        if op = VIRGL_CCMD_CREATE_OBJECT then
            let id = if kind = VIRGL_OBJ_SURFACE || kind = VIRGL_OBJ_SAMPLER_VIEW then words.[p + 1] else 0
            resource id
            objects.[struct (ctx, words.[p])] <- struct (kind, id)
            if kind = VIRGL_OBJ_SHADER then shaders <- shaders + 1
        elif op = VIRGL_CCMD_DESTROY_OBJECT then
            check (objects.Remove(struct (ctx, words.[p]))) "destroyed an unknown object"
        elif op = VIRGL_CCMD_BIND_OBJECT then uses kind words.[p]
        elif op = VIRGL_CCMD_BIND_SHADER then uses VIRGL_OBJ_SHADER words.[p]
        elif op = VIRGL_CCMD_SET_FRAMEBUFFER_STATE then
            for i = p + 1 to p + len - 1 do uses VIRGL_OBJ_SURFACE words.[i]
        elif op = VIRGL_CCMD_SET_SAMPLER_VIEWS then
            for i = p + 2 to p + len - 1 do uses VIRGL_OBJ_SAMPLER_VIEW words.[i]
        elif op = VIRGL_CCMD_SET_VERTEX_BUFFERS then
            for i in p + 2 .. 3 .. p + len - 1 do
                resource words.[i]
                if words.[i] <> 0 then boundVertices.Add words.[i]
        elif op = VIRGL_CCMD_RESOURCE_COPY_REGION then
            resource words.[p]
            resource words.[p + 5]
        elif op = VIRGL_CCMD_BLIT then
            resource words.[p + 3]
            resource words.[p + 12]
        elif op = VIRGL_CCMD_SET_UNIFORM_BUFFER then resource words.[p + 4]
        elif op = VIRGL_CCMD_SET_INDEX_BUFFER || op = VIRGL_CCMD_RESOURCE_INLINE_WRITE then resource words.[p]
        pos <- p + len
    shaders

let execute (cmd: KPtr) (reqLen: int) =
    let word off = System.BitConverter.ToInt32(memory, cmd + off)
    let op, ctx, id = word 0, word 16, word 24
    let size =
        match op with
        | 0x102 | 0x202 | 0x203 -> 32
        | 0x106 -> 48
        | 0x200 -> 96
        | 0x201 -> 24
        | 0x204 | 0x205 | 0x206 -> 72
        | 0x207 -> 32 + id
        | _ -> failwithf "unexpected command %x" op
    if reqLen <> size then failwithf "command %x has %d bytes" op reqLen
    let known () = if not (hostResources.ContainsKey id) then failwithf "command %x names unknown resource %x" op id
    let mutable shaders = 0
    match op with
    | 0x200 ->
        check (word 28 = 0 && not (contexts.ContainsKey ctx)) "bad or duplicate context"
        virgl_renderer_context_create(ctx, id, System.Text.Encoding.ASCII.GetString(memory, cmd + 32, id)) |> succeeded "context create"
        contexts.Add(ctx, HashSet<int>())
        lastBirth <- lastBirth + 1
        births.[ctx] <- lastBirth
    | 0x201 ->
        attachedTo ctx |> ignore
        virgl_renderer_context_destroy ctx
        contexts.Remove ctx |> ignore
        for key in Seq.toArray objects.Keys do
            let struct (owner, _) = key
            if owner = ctx then objects.Remove key |> ignore
    | 0x204 ->
        check (not (hostResources.ContainsKey id)) "resource ID is in use"
        check (id < 0x40000000 || longLived.Add id) "reused a long-lived resource ID"
        let args = Array.init 11 (fun i -> word (24 + i * 4))
        virgl_renderer_resource_create(args, 0n, 0) |> succeeded "resource create"
        hostResources.Add(id, struct (0n, 0, 0))
        shapes.[id] <- args
        written.Remove id |> ignore
    | 0x106 ->
        known ()
        let struct (old, _, _) = hostResources.[id]
        let start = System.BitConverter.ToInt64(memory, cmd + 32) - dmaBase
        let length = word 40
        check (old = 0n && word 28 = 1 && start > 0L && length > 0 && start + int64 length <= int64 memory.Length) "bad backing"
        for page = int start / 4096 to (int start + length - 1) / 4096 do check pageUsed.[page] "attached a free page"
        let block = allocationOf (int start)
        check (int start + length <= block + allocations.[block] * 4096) "backing spans two allocations"
        for KeyValue(other, struct (iov, first, bytes)) in hostResources do
            if iov <> 0n && first < int start + length && int start < first + bytes then
                failwithf "resources %x and %x share backing" id other
        let iov = Marshal.AllocHGlobal 16
        Marshal.WriteIntPtr(iov, memoryPin.AddrOfPinnedObject() + nativeint start)
        Marshal.WriteIntPtr(iov, 8, nativeint length)
        virgl_renderer_resource_attach_iov(id, iov, 1) |> succeeded "attach backing"
        hostResources.[id] <- struct (iov, int start, length)
    | 0x102 ->
        known ()
        for KeyValue(live, attached) in contexts do
            if attached.Contains id then failwithf "released resource %x while context %d has it" id live
        let struct (iov, _, _) = hostResources.[id]
        if iov <> 0n then virgl_renderer_resource_detach_iov(id, [| 0n |], [| 0 |])
        virgl_renderer_resource_unref id
        if iov <> 0n then Marshal.FreeHGlobal iov
        hostResources.Remove id |> ignore
    | 0x202 ->
        known ()
        check ((attachedTo ctx).Add id) "attached a resource twice"
        virgl_renderer_ctx_attach_resource(ctx, id)
    | 0x203 ->
        known ()
        check ((attachedTo ctx).Remove id) "detached a resource that was not attached"
        virgl_renderer_ctx_detach_resource(ctx, id)
    | 0x205 | 0x206 ->
        let target = word 56
        check ((attachedTo ctx).Contains target) "transfer of an unattached resource"
        let struct (iov, start, length) = hostResources.[target]
        check (iov <> 0n) "transfer without backing"
        let box = Array.init 6 (fun i -> word (24 + i * 4))
        // Guest pages serve one context, from their allocation to their release.
        let block = allocationOf start
        if not (backingUser.ContainsKey block) then backingUser.Add(block, births.[ctx])
        check (backingUser.[block] = births.[ctx]) "guest pages were reused by another context"
        if op = 0x205 && shapes.[target].[1] = RENDER_TARGET_BUFFER then
            let bytes = box.[3]
            check (bytes = shapes.[target].[4] || not (written.Contains target)) "partial upload over earlier contents"
            for i = start + bytes to (start + length + 4095) / 4096 * 4096 - 1 do
                check (memory.[i] = 0uy) "backing past the upload is not zero"
            written.Add target |> ignore
        let offset = System.BitConverter.ToInt64(memory, cmd + 48)
        // Without an iovec of its own, a transfer uses the attached backing.
        (if op = 0x205 then virgl_renderer_transfer_write_iov(target, ctx, word 60, word 64, word 68, box, offset, null, 0)
         else virgl_renderer_transfer_read_iov(target, ctx, word 60, word 64, word 68, box, offset, null, 0))
        |> succeeded "transfer"
    | _ ->
        let words = Array.init (id / 4) (fun i -> word (32 + i * 4))
        shaders <- inspect ctx words
        virgl_renderer_submit_cmd(words, ctx, words.Length) |> succeeded "submit"
    shaders

let mutable availSeen = 0
let vqNotifyModernM (_: MmioBase) (_: MmioBase) (_: int) queue =
    check (locked && queue = 0) "rang the wrong queue, or rang without the lock"
    let desc, avail, used = vqGetK vgpuQI vqfDescBase, vqGetK vgpuQI vqfAvailBase, vqGetK vgpuQI vqfUsedBase
    let mask = vqGetI vgpuQI vqfSize - 1
    check (kRd16 avail 2<bytes> = ((availSeen + 1) &&& 0xffff)) "expected exactly one new request"
    let head = kRd16 avail (vqAvailOff (availSeen &&& mask))
    availSeen <- (availSeen + 1) &&& 0xffff
    let span index = // address, length, flags, next
        let d = kAdd desc (vqDescOff index)
        struct (int (kRd64 d 0<bytes> - dmaBase), kRd32 d 8<bytes>, kRd16 d 12<bytes>, kRd16 d 14<bytes>)
    let struct (request, reqLen, reqFlags, next) = span head
    let struct (reply, replyLen, replyFlags, _) = span next
    check (reqFlags = 1 && replyFlags = 2 && (request + reqLen <= reply || reply + replyLen <= request)) "bad descriptor chain"
    // The posted lengths are the ones that the actor granted for this command.
    let chain = V.value (actor (V.message V.descriptor 0))
    check (D.requestBytes chain = reqLen && D.responseBytes chain = replyLen && replyLen = 24) "request differs from the actor's grant"
    let op, flags, ctx = kRd32 request 0<bytes>, kRd32 request 4<bytes>, kRd32 request 16<bytes>
    let start = Stopwatch.GetTimestamp()
    boundVertices.Clear()
    let refused = op = refuse
    let shaders = if refused then 0 else execute request reqLen
    if flags &&& 1 <> 0 then glFinish()
    let named =
        if op = 0x205 || op = 0x206 then kRd32 request 56<bytes>
        elif op = 0x200 || op = 0x201 || op = 0x207 then 0
        else kRd32 request 24<bytes>
    history.Add { Opcode = op; Context = ctx; ReqBytes = reqLen; Fenced = flags &&& 1 <> 0
                  Ticks = Stopwatch.GetTimestamp() - start; ShaderCreates = shaders
                  Resource = named; Vertices = boundVertices.ToArray() }
    if refused then refuse <- 0
    kWr32 reply 0<bytes> (if refused then 0x1200 else V.ok) // RESP_ERR_UNSPEC
    kWr32 reply 4<bytes> (flags &&& 1)
    kWr64 reply 8<bytes> (kRd64 request 8<bytes>)
    kWr32 reply 16<bytes> ctx
    let index = kRd16 used 2<bytes>
    kWr32 (kAdd used (vqUsedElemOff (index &&& mask))) 0<bytes> head
    kWr32 (kAdd used (vqUsedElemOff (index &&& mask))) 4<bytes> replyLen
    kWr16 used 2<bytes> (index + 1)

// One thread, so a contended lock is an error rather than a wait.
let vgpuTryLock () =
    if locked then false
    else
        locked <- true
        true
let vgpuLock () = check (vgpuTryLock ()) "the command page is already locked"
let vgpuUnlock () =
    check locked "unlocked a free command page"
    locked <- false

// Shared buffers and their owners. No test redeems an image into a buffer.
let buffers = Dictionary<int, struct (KPtr * int)>()
let bufRefs buf = if buffers.ContainsKey buf then 1 else 0
let bufLen buf = match buffers.TryGetValue buf with | true, struct (_, length) -> length | _ -> 0
let bufSpan buf off = bufLen buf - off
let bufAtPtr buf off count : KPtr =
    let struct (start, length) = buffers.[buf]
    check (off >= 0 && off + count <= length) "copied outside a shared buffer"
    start + off
let mutable owner = 7
let deadOwners = HashSet<int>()
let bufMe () = owner
let vgpuExportOwnerGone id = deadOwners.Contains id
let vgpuExportStamp (_: int) : int64 = failwith "no image was redeemed"
let vgpuCompletePresent (_: int) : unit = failwith "no presentation is pending"
FS
sed -n '/^let vgpuIsVirglReady /,/^let private vgpuRect /{ /^let private vgpuRect /!p; }
/^let private vgpuReportFailure /,/^$/p
/^let private vgpuTakeControl /,/^$/p
/^let private vgpuAttach /,/^$/p
/^let private vgpuReleaseResource /,/^let private vgpuHostWindow /{ /^let private vgpuHostWindow /!p; }' "$host"
# Everything from transfers to image release, without the image buffer tokens.
sed -n '/^let private vgpu3dTransferBox /,/^let vgpuSubmitUser3d /{ /^let vgpuSubmitUser3d /!p; }' "$host" |
    sed '/^let private vgpuExportStamp /,/^$/d; /^let private vgpuExportSetStamp /,/^$/d
/^let vgpuIsImage /,/^$/d; /^let private vgpuExportHeld /,/^$/d; /^let private vgpuExportOwnerGone /,/^$/d
/^let private vgpuTakeImageLocked /,/^$/d; /^let vgpuTakeImage /,/^$/d; /^let vgpuImageFits /,/^$/d'
cat <<'FS'

// An 8x8 frame that defines all the state it uses: clear, then a full-screen
// triangle scissored to the left half. Every session uses the same key, client
// resource IDs and object handles. The ink is an immediate of fragment shader 7,
// because scoped streams may set no constants but the vertex shader's correction.
let key = 5
let side = 8
let f32 (v: float32) = System.BitConverter.SingleToInt32Bits v
let packet op kind (body: int[]) = Array.append [| op ||| (kind <<< 8) ||| (body.Length <<< 16) |] body
let shader handle stage (text: string) =
    let raw = Array.zeroCreate<byte> ((text.Length + 4) / 4 * 4) // NUL terminated
    System.Text.Encoding.ASCII.GetBytes(text).CopyTo(raw, 0)
    let words = Array.init (raw.Length / 4) (fun i -> System.BitConverter.ToInt32(raw, i * 4))
    Array.append
        (packet VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SHADER
            (Array.append [| handle; stage; text.Length + 1; text.Length + 512; 0 |] words))
        (packet VIRGL_CCMD_BIND_SHADER 0 [| handle; stage |])
let vertexText = "VERT\nDCL IN[0]\nDCL OUT[0], POSITION\nDCL CONST[0]\n  0: MUL OUT[0], IN[0], CONST[0]\n  1: END\n"
let fragmentText (c: float32[]) =
    sprintf "FRAG\nDCL OUT[0], COLOR\nIMM[0] FLT32 {%.4f, %.4f, %.4f, %.4f}\n  0: MOV OUT[0], IMM[0]\n  1: END\n" c.[0] c.[1] c.[2] c.[3]
let frame (clear: float32[]) (ink: float32[]) =
    let create kind body = packet VIRGL_CCMD_CREATE_OBJECT kind body
    let bind kind handle = packet VIRGL_CCMD_BIND_OBJECT kind [| handle |]
    let scissor width = packet VIRGL_CCMD_SET_SCISSOR_STATE 0 [| 0; 0; width ||| (side <<< 16) |]
    let half = f32 (float32 side / 2.0f)
    Array.concat
        [ create VIRGL_OBJ_SURFACE [| 1; 1; 1; 0; 0 |]
          packet VIRGL_CCMD_SET_FRAMEBUFFER_STATE 0 [| 1; 0; 1 |]
          create VIRGL_OBJ_BLEND [| 2; 0; 0; 15 <<< 27; 0; 0; 0; 0; 0; 0; 0 |]
          bind VIRGL_OBJ_BLEND 2
          create VIRGL_OBJ_DSA [| 3; 0; 0; 0; 0 |]
          bind VIRGL_OBJ_DSA 3
          // Depth clip, scissor, half pixel center, bottom edge rule.
          create VIRGL_OBJ_RASTERIZER [| 4; 0x60004002; f32 1.0f; 0; 0; f32 1.0f; 0; 0; 0 |]
          bind VIRGL_OBJ_RASTERIZER 4
          packet VIRGL_CCMD_SET_VIEWPORT_STATE 0 [| 0; half; half; f32 0.5f; half; half; f32 0.5f |]
          scissor side
          packet VIRGL_CCMD_CLEAR 0 (Array.concat [ [| 4 |]; Array.map f32 clear; [| 0; 0; 0 |] ])
          scissor (side / 2)
          create VIRGL_OBJ_VERTEX_ELEMENTS [| 5; 0; 0; 0; 31 |] // R32G32B32A32_FLOAT
          bind VIRGL_OBJ_VERTEX_ELEMENTS 5
          packet VIRGL_CCMD_SET_VERTEX_BUFFERS 0 [| 16; 0; 2 |]
          shader 6 0 vertexText
          shader 7 1 (fragmentText ink)
          packet VIRGL_CCMD_SET_CONSTANT_BUFFER 0 (Array.append [| 0; 0 |] (Array.map f32 [| 1.0f; -1.0f; 1.0f; 1.0f |]))
          packet VIRGL_CCMD_DRAW_VBO 0 [| 0; 3; 4; 0; 1; 0; 0; 0; 0; 0; 2; 0 |] ]
let copyTarget = packet VIRGL_CCMD_RESOURCE_COPY_REGION 0 [| 3; 0; 0; 0; 0; 1; 0; 0; 0; 0; side; side; 1 |]
let clearOnly (color: float32[]) = // names no resource but the target
    Array.concat
        [ packet VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SURFACE [| 1; 1; 1; 0; 0 |]
          packet VIRGL_CCMD_SET_FRAMEBUFFER_STATE 0 [| 1; 0; 1 |]
          packet VIRGL_CCMD_CLEAR 0 (Array.concat [ [| 4 |]; Array.map f32 color; [| 0; 0; 0 |] ]) ]
let stateOnly = packet VIRGL_CCMD_SET_BLEND_COLOR 0 [| 0; 0; 0; 0 |] // leaves every pixel alone

let texture id uploadOffset : RenderUser3dResource =
    { ClientResId = id; Target = RENDER_TARGET_TEX2D; Format = RENDER_FMT_BGRA8_UNORM
      Bind = RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW; Width = side; Height = side
      ByteSize = side * side * 4; UploadOffset = uploadOffset; UploadBytes = 0 }
let target = texture 1 (-key)
let vertices : RenderUser3dResource =
    { ClientResId = 2; Target = RENDER_TARGET_BUFFER; Format = RENDER_FMT_R8_UNORM; Bind = RENDER_BIND_VERTEX_BUFFER
      Width = 48; Height = 1; ByteSize = 48; UploadOffset = 0; UploadBytes = 48 }
// The same shape with other positions: this triangle covers only the left quarter.
let moved = { vertices with UploadOffset = 64 }
let padded = { vertices with Width = 64; ByteSize = 64; UploadBytes = 64 }
let largest = 4 * 1024 * 1024

let red, blue = [| 1.0f; 0.0f; 0.0f; 1.0f |], [| 0.0f; 0.0f; 1.0f; 1.0f |]
let cyan, yellow = [| 0.0f; 1.0f; 1.0f; 1.0f |], [| 1.0f; 1.0f; 0.0f; 1.0f |]
let magenta, nothing = [| 1.0f; 0.0f; 1.0f; 1.0f |], [| 0.0f; 0.0f; 0.0f; 0.0f |]
let expectSplit name split (left: float32[]) (right: float32[]) (pixels: byte[]) =
    for i = 0 to side * side - 1 do
        let color = if i % side < split then left else right
        let want = [| color.[2]; color.[1]; color.[0]; color.[3] |] |> Array.map (fun v -> byte (v * 255.0f))
        let got = Array.sub pixels (i * 4) 4
        if got <> want then failwithf "%s: pixel (%d,%d) is %A, not %A" name (i % side) (i / side) got want
let expect name left right pixels = expectSplit name (side / 2) left right pixels

// Read a resource from the renderer, through the one context that has it.
let readBox id width height stride bytes =
    let holders = [| for KeyValue(ctx, attached) in contexts do if attached.Contains id then ctx |]
    check (id <> 0 && holders.Length <= 1) "resource is missing, or shared between contexts"
    let data = Array.create bytes 0xA5uy
    let pin = GCHandle.Alloc(data, GCHandleType.Pinned)
    try
        let iov = [| pin.AddrOfPinnedObject(); nativeint data.Length |]
        let ctx = if holders.Length = 0 then 0 else holders.[0]
        virgl_renderer_transfer_read_iov(id, ctx, 0, stride, data.Length, [| 0; 0; 0; width; height; 1 |], 0L, iov, 1)
        |> succeeded "device read"
    finally pin.Free()
    data
let readDevice id = readBox id side side (side * 4) (side * side * 4)
let readBuffer id bytes = readBox id bytes 1 bytes bytes
let deviceOf seam = renderCacheDevice seam 0 key
let pixelsOf seam = readDevice (deviceOf seam)

let session scoped =
    let seam = renderTableCreate 1
    check (renderGrantCache seam 0 = RENDER_OK) "persistence grant failed"
    if scoped then check (renderGrantContext seam 0 = RENDER_OK) "context grant failed"
    seam
// Resources of one context that still have guest backing.
let backedIn ctx =
    [| for KeyValue(id, struct (iov, _, _)) in hostResources do
         if iov <> 0n && contexts.[ctx].Contains id then id |]
// Between driver calls, the only guest pages besides the fixture's are those of kept
// vertex buffers: one per kept context, each alone in an allocation of its own size.
let fixedBlocks = HashSet<KPtr>()
let checkBackings () =
    let blocks = HashSet<KPtr>()
    blocks.UnionWith fixedBlocks
    let users = HashSet<int>()
    let mutable total = 0
    for KeyValue(id, struct (iov, start, length)) in hostResources do
        if iov <> 0n then
            let holders = [| for KeyValue(ctx, attached) in contexts do if attached.Contains id then ctx |]
            check (holders.Length = 1 && holders.[0] >= V.firstContext) "a backed resource outlived its context"
            check (users.Add holders.[0]) "a context kept two backed resources"
            let block = allocationOf start
            check (start = block && blocks.Add block) "a kept buffer has no allocation of its own"
            check (length <= largest && allocations.[block] = (length + 4095) / 4096) "a kept buffer has the wrong size"
            total <- total + allocations.[block] * 4096
    check (blocks.Count = allocations.Count) "guest pages outlived their host mapping"
    check (total <= 4 * largest) "kept buffers exceed 16 MiB"
// Run one driver call. Returns its result, the commands it executed and its time.
let measure call =
    let mark = history.Count
    let start = Stopwatch.GetTimestamp()
    let result : int = call ()
    let ticks = Stopwatch.GetTimestamp() - start
    check (not locked && vgpuHead = -1 && vgpuControlLive && vgpuVirgl) "the driver kept the lock or lost the device"
    checkBackings ()
    struct (result, history.GetRange(mark, history.Count - mark), ticks)
let submitFrom uploadBuf name seam resources words =
    let struct (rc, commands, ticks) =
        measure (fun () -> vgpuSubmitUser3dFor seam 0 resources words uploadBuf 0 -1)
    check (rc = RENDER_OK) (sprintf "%s failed: %d" name rc)
    struct (commands, ticks)
let submit name seam resources words = submitFrom 1 name seam resources words
let count op (commands: ResizeArray<HostCommand>) = commands |> Seq.filter (fun c -> c.Opcode = op) |> Seq.length
let shaders (commands: ResizeArray<HostCommand>) = commands |> Seq.sumBy (fun c -> c.ShaderCreates)
let contextOf (commands: ResizeArray<HostCommand>) =
    let used = commands |> Seq.filter (fun c -> c.Opcode = 0x207) |> Seq.map (fun c -> c.Context) |> Seq.distinct |> Seq.toArray
    check (used.Length = 1) "a submission did not use exactly one context"
    used.[0]
let warm name expected (commands: ResizeArray<HostCommand>) =
    check (count 0x200 commands = 0 && count 0x201 commands = 0) (name + ": created or destroyed a context")
    check (contextOf commands = expected) (name + ": moved to another context")
// The vertex buffer that a draw bound. It must have the descriptor's shape, and must
// have been uploaded by the same submission.
let vertexOf name (r: RenderUser3dResource) (commands: ResizeArray<HostCommand>) =
    let ids = commands |> Seq.collect (fun c -> c.Vertices) |> Seq.distinct |> Seq.toArray
    check (ids.Length = 1) (name + ": did not bind exactly one vertex buffer")
    let shape = shapes.[ids.[0]]
    check (shape.[1] = r.Target && shape.[3] = r.Bind && shape.[4] = r.Width) (name + ": bound a buffer of another shape")
    let uploads = commands |> Seq.filter (fun c -> c.Opcode = 0x205 && c.Resource = ids.[0]) |> Seq.length
    check (uploads = 1) (name + ": did not upload its vertex buffer once")
    ids.[0]
// The same, for a draw whose buffer must stay with its context.
let kept name r ctx commands =
    let id = vertexOf name r commands
    check (backedIn ctx = [| id |]) (name + ": did not keep the vertex buffer")
    id
// The same, for a draw that must find its buffer there: one transfer, one stream.
let warmDraw name r ctx id (commands: ResizeArray<HostCommand>) =
    warm name ctx commands
    let opcodes = commands |> Seq.map (fun c -> c.Opcode) |> Seq.toList
    check (opcodes = [ 0x205; 0x207 ]) (sprintf "%s: ran %A, not one upload and one submission" name (List.map (sprintf "%03x") opcodes))
    check (commands |> Seq.forall (fun c -> c.Fenced)) (name + ": has an unfenced command")
    check (kept name r ctx commands = id) (name + ": replaced the kept vertex buffer")
let drawWith name seam (r: RenderUser3dResource) clear ink =
    let struct (commands, _) = submit name seam [| target; r |] (frame clear ink)
    commands
let draw name seam clear ink = drawWith name seam vertices clear ink
let drop seam = measure (fun () -> vgpuDropImages seam; 0) |> ignore

let test () =
    vqCtxInit ()
    check (vqSetupRing vgpuQI 8 <> kptrNull) "no ring"
    vgpuCmdBuf <- vqAllocPages vgpuCmdBufPages
    let guard = vqAllocPages 1<pages>
    check (guard = vgpuCmdBuf + int vgpuCmdBufPages * 4096) "guard page is elsewhere"
    System.Array.Fill(memory, 0xA5uy, guard, 4096)
    vgpuEntry <- 1L
    vgpuControlLive <- true
    vgpuVirgl <- true
    let upload, readback = vqAllocPages 1<pages>, vqAllocPages 1<pages>
    let large = vqAllocPages (largest / 4096 * 1<pages>)
    buffers.Add(1, struct (upload, 128))
    buffers.Add(2, struct (readback, side * side * 4))
    buffers.Add(3, struct (large, largest))
    let everywhere = [| -1.0f; -1.0f; 0.0f; 1.0f; 3.0f; -1.0f; 0.0f; 1.0f; -1.0f; 3.0f; 0.0f; 1.0f |]
    let quarter = [| -4.5f; -1.0f; 0.0f; 1.0f; -0.5f; -1.0f; 0.0f; 1.0f; -0.5f; 3.0f; 0.0f; 1.0f |]
    for start, positions in [ upload, everywhere; upload + moved.UploadOffset, quarter; large, everywhere ] do
        positions |> Array.iteri (fun i v -> kWr32 start (i * 4<bytes>) (f32 v))
    fixedBlocks.UnionWith allocations.Keys
    let pagesBefore = Array.copy pageUsed

    // Two sessions of one owner, alike in everything but color.
    let a, b, legacy = session true, session true, session false
    let coldA = draw "first session" a red cyan
    let coldB = draw "second session" b blue yellow
    printfn "renderer: %s" (Marshal.PtrToStringAnsi(glGetString 0x1F01u))
    let ctxA, ctxB = contextOf coldA, contextOf coldB
    check (ctxA <> ctxB && Seq.forall (fun c -> c >= 4 && c <= 67) [ ctxA; ctxB ]) "sessions share a context, or use a reserved one"
    check (count 0x200 coldA = 1 && count 0x200 coldB = 1 && shaders coldA = 2 && shaders coldB = 2) "cold submission is incomplete"
    check (deviceOf a <> deviceOf b) "sessions share a texture"
    let slotA, slotB = kept "first session" vertices ctxA coldA, kept "second session" vertices ctxB coldB
    check (slotA <> slotB) "sessions share a vertex buffer"
    let bothIntact name =
        pixelsOf a |> expect (name + ", first session") cyan red
        pixelsOf b |> expect (name + ", second session") yellow blue
    bothIntact "cold"

    // The same submission in both modes, interleaved so that neither pays for the
    // other's JIT or renderer warmup.
    draw "legacy" legacy red cyan |> ignore
    let good = frame red cyan
    let repeats = 12
    let costs = [| for _ in 1 .. 2 -> ResizeArray<HostCommand>() |]
    let elapsed = [| 0L; 0L |]
    for i = 1 to repeats do
        // New vertices for every draw. The last ones are the originals.
        let dynamic = if i % 2 = 1 then moved else vertices
        for mode, seam in [ 0, legacy; 1, a ] do
            let struct (commands, ticks) = submit "repeat" seam [| target; dynamic |] good
            if mode = 0 then
                check (contextOf commands = 1 && count 0x200 commands = 1 && count 0x201 commands = 1 && shaders commands = 2)
                      "legacy submission no longer has a context of its own"
                check (commands.Count = 9) "legacy submission no longer has nine commands"
                check (not (hostResources.ContainsKey(vertexOf "legacy" dynamic commands))) "legacy submission kept its vertex buffer"
            else
                warmDraw "repeat" dynamic ctxA slotA commands
                check (shaders commands = 0) "repeat created a shader again"
            costs.[mode].AddRange commands
            elapsed.[mode] <- elapsed.[mode] + ticks
    bothIntact "warm"
    pixelsOf legacy |> expect "legacy" cyan red
    let micros (ticks: int64) = float ticks * 1e6 / float Stopwatch.Frequency / float repeats
    let fences (commands: ResizeArray<HostCommand>) = commands |> Seq.filter (fun c -> c.Fenced) |> Seq.length
    printfn "per submission, mean of %d (a fence is a host glFinish, not a VirtIO wait):" repeats
    for mode, name in [ 0, "legacy"; 1, "scoped" ] do
        let commands = costs.[mode]
        let per total = float total / float repeats
        let requestBytes = commands |> Seq.sumBy (fun c -> c.ReqBytes)
        let deviceTicks = commands |> Seq.sumBy (fun c -> c.Ticks)
        // The device's share includes this fixture's checks of each command.
        printfn "  %s: %.2f commands, %.1f request bytes, %.2f fences, %.2f shader creates, %.1f us (%.1f us in the host device)"
            name (per commands.Count) (per requestBytes) (per (fences commands))
            (per (shaders commands)) (micros elapsed.[mode]) (micros deviceTicks)
        commands |> Seq.countBy (fun c -> c.Opcode) |> Seq.sort
        |> Seq.map (fun (op, n) -> sprintf "%03x x%.2f" op (per n)) |> String.concat ", " |> printfn "    %s"
    check (costs.[1].Count < costs.[0].Count && fences costs.[1] <= fences costs.[0]) "scoped submissions are not cheaper"

    // Rejected before any command, although context A has a live shader 7.
    let foreign = Array.copy good
    foreign.[2] <- deviceOf b // the surface's resource
    for name, words, expected in
        [ "stale object", packet VIRGL_CCMD_BIND_SHADER 0 [| 7; 1 |], RENDER_ERR_BAD_OBJECT
          "foreign resource", foreign, RENDER_ERR_BAD_HANDLE
          "truncated stream", Array.sub good 0 (good.Length - 1), RENDER_ERR_BAD_STREAM ] do
        let struct (rc, commands, _) = measure (fun () -> vgpuSubmitUser3dFor a 0 [| target; vertices |] words 1 0 -1)
        check (rc = expected) (sprintf "%s returned %d" name rc)
        check (commands.Count = 0) (name + " reached the device")
    bothIntact "after rejections"
    let after = draw "after rejections" a red cyan
    warmDraw "after rejections" vertices ctxA slotA after
    check (shaders after = 0) "a rejection discarded the replay state"

    // Another shader under a handle that is already in use, and back.
    let changed = draw "changed shader" a red magenta
    warmDraw "changed shader" vertices ctxA slotA changed
    check (shaders changed > 0) "changed shader was not created"
    pixelsOf a |> expect "changed shader" magenta red
    check (shaders (draw "changed repeat" a red magenta) = 0) "changed shader was created twice"
    pixelsOf a |> expect "changed repeat" magenta red
    draw "restored shader" a red cyan |> ignore
    bothIntact "restored shader"

    // Both sessions replace their vertices in turn, out of step with each other.
    for i = 1 to 4 do
        let first, second = if i % 2 = 1 then moved, vertices else vertices, moved
        let split r = if r = moved then side / 4 else side / 2
        drawWith "interleaved first" a first red cyan |> warmDraw "interleaved first" first ctxA slotA
        drawWith "interleaved second" b second blue yellow |> warmDraw "interleaved second" second ctxB slotB
        pixelsOf a |> expectSplit "interleaved first" (split first) cyan red
        pixelsOf b |> expectSplit "interleaved second" (split second) yellow blue
    draw "restored vertices" b blue yellow |> warmDraw "restored vertices" vertices ctxB slotB
    bothIntact "restored vertices"

    // With a readback there are two backed resources, so this draw keeps neither.
    let struct (rc, both, _) =
        measure (fun () -> vgpuSubmitUser3dFor a 0 [| target; vertices; texture 3 0 |] (Array.append good copyTarget) 1 2 2)
    check (rc = RENDER_OK) (sprintf "draw with readback failed: %d" rc)
    warm "draw with readback" ctxA both
    let shared = vertexOf "draw with readback" vertices both
    check (shared <> slotA && not (hostResources.ContainsKey shared)) "draw with readback used a kept vertex buffer"
    Array.sub memory readback (side * side * 4) |> expect "draw with readback" cyan red

    // The renderer gives a buffer exactly one use. A combined one is refused before any
    // command, and the kept buffer of the same size stays as it was.
    let slot = draw "before other bindings" a red cyan |> kept "before other bindings" vertices ctxA
    let original = Array.sub memory upload vertices.Width
    let intact name =
        check (backedIn ctxA = [| slot |]) (name + ": the kept vertex buffer is gone")
        check (readBuffer slot vertices.Width = original) (name + ": the kept vertex buffer was overwritten")
    let vertexUse, indexUse, constantUse = RENDER_BIND_VERTEX_BUFFER, RENDER_BIND_INDEX_BUFFER, RENDER_BIND_CONSTANT_BUFFER
    for bind in [ vertexUse ||| indexUse; vertexUse ||| constantUse; indexUse ||| constantUse
                  vertexUse ||| indexUse ||| constantUse ] do
        let name = sprintf "combined binding %x" bind
        let combined = { moved with Bind = bind }
        let struct (rc, commands, _) =
            measure (fun () -> vgpuSubmitUser3dFor a 0 [| target; combined |] (frame blue yellow) 1 0 -1)
        check (rc = RENDER_ERR_BAD_BIND) (sprintf "%s returned %d" name rc)
        check (commands.Count = 0) (name + " reached the device")
        intact name
        pixelsOf a |> expect name cyan red
        drawWith name a moved red cyan |> warmDraw (name + ", then vertices") moved ctxA slot
        pixelsOf a |> expectSplit (name + ", then vertices") (side / 4) cyan red
        draw name a red cyan |> warmDraw (name + ", then the originals") vertices ctxA slot
        pixelsOf a |> expect (name + ", then the originals") cyan red

    // An index buffer of the same size, with other contents, gets a resource of its own
    // for one submission. That one only clears, so it cannot need the kept buffer.
    let indices = { moved with Bind = indexUse }
    let struct (cleared, _) = submit "index buffer" a [| target; indices |] (clearOnly magenta)
    warm "index buffer" ctxA cleared
    let uploads = cleared |> Seq.filter (fun c -> c.Opcode = 0x205) |> Seq.map (fun c -> c.Resource) |> Seq.toArray
    check (uploads.Length = 1 && uploads.[0] <> slot) "index buffer was not uploaded once to a resource of its own"
    check (shapes.[uploads.[0]].[3] = indexUse && shapes.[uploads.[0]].[4] = indices.Width) "index buffer has another shape"
    check (not (hostResources.ContainsKey uploads.[0])) "index buffer outlived its submission"
    check (cleared |> Seq.forall (fun c -> c.Resource <> slot && c.Vertices.Length = 0)) "index buffer submission used the kept vertex buffer"
    intact "index buffer"
    pixelsOf a |> expect "index buffer" magenta magenta
    draw "after index buffer" a red cyan |> warmDraw "after index buffer" vertices ctxA slot
    pixelsOf a |> expect "after index buffer" cyan red

    // Another shape is another resource, and the old one goes with its pages.
    for name, r in [ "larger buffer", padded; "original shape", vertices ] do
        let old = (backedIn ctxA).[0]
        let commands = drawWith name a r red cyan
        warm name ctxA commands
        let id = kept name r ctxA commands
        check (id <> old && not (hostResources.ContainsKey old)) (name + ": the previous buffer is still in use")
        pixelsOf a |> expect name cyan red
        let next = { r with UploadOffset = moved.UploadOffset }
        drawWith name a next red cyan |> warmDraw (name + ", replaced") next ctxA id
        pixelsOf a |> expectSplit (name + ", replaced") (side / 4) cyan red

    // An upload that does not fill the buffer gets a new resource and new pages. The
    // device checks that the rest of them is zero.
    for name, full, r in
        [ "partial upload", padded, { padded with UploadOffset = moved.UploadOffset; UploadBytes = 48 }
          "slack after the buffer", vertices, { moved with ByteSize = 64 } ] do
        let before = drawWith name a full red cyan |> kept name full ctxA
        let commands = drawWith name a r red cyan
        warm name ctxA commands
        let id = vertexOf name r commands
        check (id <> before && not (hostResources.ContainsKey id)) (name + ": used or became a kept buffer")
        pixelsOf a |> expectSplit name (side / 4) cyan red
        let after = drawWith name a full red cyan |> kept name full ctxA
        pixelsOf a |> expect (name + ", then a full one") cyan red
        drawWith name a full red cyan |> warmDraw (name + ", repeated") full ctxA after
    draw "sibling of shape changes" b blue yellow |> warmDraw "sibling of shape changes" vertices ctxB slotB
    bothIntact "after shape changes"

    // The device refuses a command while the context has a kept buffer. Both go, and
    // the next draw starts afresh. The attachment is refused after a change of shape.
    let failing = session true
    for opcode, r in [ 0x207, vertices; 0x205, vertices; 0x106, padded ] do
        let name = sprintf "refused command %03x" opcode
        let commands = draw name failing red cyan
        let ctx = contextOf commands
        let old = kept name vertices ctx commands
        refuse <- opcode
        let struct (rc, _, _) = measure (fun () -> vgpuSubmitUser3dFor failing 0 [| target; r |] good 1 0 -1)
        check (refuse = 0 && rc <> RENDER_OK) (name + ": did not fail the submission")
        check (not (contexts.ContainsKey ctx) && not (hostResources.ContainsKey old)) (name + ": left the context or its buffer")
        let retry = drawWith name failing r red cyan
        check (count 0x200 retry = 1 && shaders retry = 2) (name + ": the next draw relied on lost state")
        check (kept name r (contextOf retry) retry <> old) (name + ": the next draw revived the old buffer")
        pixelsOf failing |> expect name cyan red
    draw "sibling of a failure" b blue yellow |> warmDraw "sibling of a failure" vertices ctxB slotB
    bothIntact "after failures"
    drop failing

    // A retained image is a copy, whatever its source shows later.
    let struct (ticket, exported, _) =
        measure (fun () -> vgpuSubmitImageFor a [| target; texture 3 0 |] copyTarget 0 1)
    check (ticket > 0) (sprintf "image export failed: %d" ticket)
    warm "image export" ctxA exported
    let image =
        seq { 0 .. vgpuExportSlots - 1 } |> Seq.map vgpuExportRec
        |> Seq.find (fun r -> kRd32 r 0<bytes> = vgpuExportPending && kRd32 r 24<bytes> = ticket)
        |> fun r -> kRd32 r 28<bytes>
    readDevice image |> expect "image" cyan red
    draw "after export" a blue yellow |> ignore
    pixelsOf a |> expect "target after export" yellow blue
    readDevice image |> expect "image after its source changed" cyan red

    // The driver's own readback, through guest backing.
    let struct (rc, copied, _) =
        measure (fun () -> vgpuSubmitUser3dFor a 0 [| target; texture 3 0 |] copyTarget 0 2 1)
    check (rc = RENDER_OK && count 0x206 copied = 1) "driver readback failed"
    warm "driver readback" ctxA copied
    Array.sub memory readback (side * side * 4) |> expect "driver readback" yellow blue

    // A released key is a new, zeroed texture, despite the scissor left behind.
    let released = deviceOf a
    check (vgpuReleaseTexture a key = RENDER_OK && not (hostResources.ContainsKey released)) "texture outlived its key"
    let struct (fresh, _) = submit "reused key" a [| target |] stateOnly
    warm "reused key" ctxA fresh
    check (deviceOf a <> released) "reused key names the released texture"
    pixelsOf a |> expect "reused key" nothing nothing

    // Dropping a session closes its context and nothing else.
    let lastA = deviceOf a
    let lastSlotA = draw "last of the first session" a red cyan |> kept "last of the first session" vertices ctxA
    drop a
    check (not (hostResources.ContainsKey lastSlotA)) "dropped session left a vertex buffer"
    check (not (contexts.ContainsKey ctxA) && not (hostResources.ContainsKey lastA) && not (hostResources.ContainsKey image))
          "dropped session left a context, texture or image"
    pixelsOf b |> expect "sibling of a dropped session" yellow blue
    let sibling = draw "sibling" b blue yellow
    warmDraw "sibling" vertices ctxB slotB sibling
    check (shaders sibling = 0) "drop discarded a sibling's shaders"
    // A new session may get the same context ID, but none of the old state.
    let again = session true
    let struct (reopened, _) = submit "new session" again [| target |] stateOnly
    check (count 0x200 reopened = 1 && deviceOf again <> lastA) "new session inherited a context or a texture"
    pixelsOf again |> expect "new session" nothing nothing
    check (shaders (draw "new session's shader" again red magenta) = 2) "new session inherited shaders"
    pixelsOf again |> expect "new session's shader" magenta red

    // A scope without any persistent key still has a context to close.
    let keyless = session true
    let struct (transient, _) = submit "keyless session" keyless [| texture 1 0; vertices |] good
    check (renderCacheLive keyless 0 = 0 && contexts.ContainsKey(contextOf transient)) "keyless session kept no context"
    let keylessSlot = kept "keyless session" vertices (contextOf transient) transient
    drop keyless
    check (not (contexts.ContainsKey(contextOf transient))) "keyless session leaked its context"
    check (not (hostResources.ContainsKey keylessSlot)) "keyless session leaked its vertex buffer"

    // An owner that died without cleanup.
    owner <- 9
    let orphan = session true
    let coldOrphan = draw "orphan" orphan red cyan
    let ctxOrphan = contextOf coldOrphan
    let orphanSlot = kept "orphan" vertices ctxOrphan coldOrphan
    let orphanTexture = deviceOf orphan
    owner <- 7
    deadOwners.Add 9 |> ignore
    measure (fun () -> vgpuReapImages (); 0) |> ignore
    check (not (contexts.ContainsKey ctxOrphan) && not (hostResources.ContainsKey orphanTexture)) "dead owner's scope was not reaped"
    check (not (hostResources.ContainsKey orphanSlot)) "dead owner's vertex buffer was not reaped"
    draw "survivor" b blue yellow |> warmDraw "survivor" vertices ctxB slotB
    pixelsOf b |> expect "survivor" yellow blue

    // Five sessions with the largest buffer exceed the global bound, which
    // checkBackings enforces. All must draw, whichever of them keep a buffer.
    let big = { vertices with Width = largest; ByteSize = largest; UploadBytes = largest }
    let crowd = [| for _ in 1 .. 5 -> session true |]
    let drawBig seam =
        let struct (commands, _) = submitFrom 3 "largest buffer" seam [| target; big |] good
        vertexOf "largest buffer" big commands |> ignore
        pixelsOf seam |> expect "largest buffer" cyan red
        commands
    let firstBig = drawBig crowd.[0]
    let ctxBig = contextOf firstBig
    let slotBig = kept "largest buffer" big ctxBig firstBig
    drawBig crowd.[0] |> warmDraw "largest buffer" big ctxBig slotBig
    for _ in 1 .. 2 do
        for seam in crowd do drawBig seam |> ignore
        let holders =
            hostResources.Values |> Seq.filter (fun (struct (iov, _, length)) -> iov <> 0n && length = largest) |> Seq.length
        check (holders >= 3) "room for kept buffers was left unused" // the small ones take part of the fourth's
    for seam in crowd do drop seam

    for seam in [ b; again; legacy ] do drop seam
    check (contexts.Count = 0 && hostResources.Count = 0 && objects.Count = 0) "contexts or resources leaked"
    check (pageUsed = pagesBefore) "backing pages leaked"
    check (Seq.forall (fun i -> memory.[guard + i] = 0xA5uy) (seq { 0 .. 4095 })) "records outgrew the command buffer"

let callbacks = GCHandle.Alloc([| 1n; 0n; 0n; 0n; 0n |], GCHandleType.Pinned)
virgl_renderer_init(1n, 9, callbacks.AddrOfPinnedObject()) |> succeeded "init" // EGL, surfaceless
try test ()
finally virgl_renderer_cleanup(1n)
printfn "PASS: scoped contexts and kept vertex buffers: isolation, warm reuse, rejection, shader, vertex and shape change, failure, bounds, export, expiry and owner death"
FS
} > "$testfile"
status=0
dotnet fsi --define:HOST_TEST --exec "$testfile" 2> "$log" || status=$?
cat "$log" >&2
# The renderer reports some errors only in its log.
if grep -Eqi 'context error|illegal (command|resource|handle|shader|surface)|shader failed|GL error' "$log"; then
    echo "FAIL: the renderer reported an error" >&2
    exit 1
fi
exit "$status"
